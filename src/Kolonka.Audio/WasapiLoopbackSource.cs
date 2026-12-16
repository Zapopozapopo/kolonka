using System.Diagnostics;

namespace Kolonka.Audio;

/// <summary>Timings of the capture supervisor (tests shorten them).</summary>
public sealed record CaptureWatchOptions
{
    /// <summary>A device that called back before and is now silent for this long is declared wedged and the capture is rebuilt.</summary>
    public TimeSpan CallbackStall { get; init; } = TimeSpan.FromSeconds(3);
    /// <summary>How often the endpoint is re-checked (default output changed, device removed) in case a notification was missed (events are lost while the PC sleeps).</summary>
    public TimeSpan EndpointPoll { get; init; } = TimeSpan.FromSeconds(2);
    /// <summary>Loop period of the supervisor (gap filling, restart signals).</summary>
    public TimeSpan Tick { get; init; } = TimeSpan.FromMilliseconds(20);
    /// <summary>Pause before retrying while the device is missing or cannot be opened.</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(1);
    /// <summary>Pause between tearing a capture down and building the next one.</summary>
    public TimeSpan RestartPause { get; init; } = TimeSpan.FromMilliseconds(300);
    /// <summary>Bound on closing a capture: a wedged driver call must not freeze the supervisor.</summary>
    public TimeSpan TeardownTimeout { get; init; } = TimeSpan.FromSeconds(3);
    /// <summary>After this long without a working capture the enumerator is re-created (an audio service restart can leave it dead).</summary>
    public TimeSpan ResetBackendAfter { get; init; } = TimeSpan.FromSeconds(10);
    /// <summary>The endpoint meter shows signal but nothing real was captured for this long: the capture client is deaf (stale loopback after a device/session reset) and is rebuilt.</summary>
    public TimeSpan DeafAfter { get; init; } = TimeSpan.FromSeconds(6);
    public double DeafMeterThreshold { get; init; } = 0.01;
    /// <summary>At most one deaf-restart per this long (an exclusive-mode app makes the meter lie, which must not cause a restart loop).</summary>
    public TimeSpan DeafRestartMinInterval { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// <see cref="IAudioSource"/> that loopback-captures a WASAPI render device (what the PC is playing).
/// <list type="bullet">
/// <item>Device null = follow the system default render device (restarts on default change).</item>
/// <item>Explicit device removed/disabled = state <see cref="AudioSourceState.WaitingForDevice"/>, retried every second.</item>
/// <item>WASAPI loopback delivers no data while nothing plays; the source fills those gaps with digital silence
/// so the RTP timeline stays continuous. Frames are flagged <see cref="AudioFrame.IsSilent"/>.</item>
/// <item>The gap filler would also hide a DEAD capture (device reset, headset asleep, endpoint switched, audio service restarted) behind a stream of
/// perfectly valid silent frames, so liveness is judged on the device's own callbacks, never on the frames we produce: no callbacks for
/// <see cref="CaptureWatchOptions.CallbackStall"/>, a changed default endpoint (notification OR polling), a removed/disabled device or a stopped
/// capture all rebuild the capture, re-resolving the endpoint.</item>
/// </list>
/// </summary>
public sealed class WasapiLoopbackSource : IAudioSource
{
    // WASAPI loopback delivers data in bursts (tens of ms apart) and nothing at all while idle.
    private static readonly TimeSpan GapThreshold = TimeSpan.FromMilliseconds(250);
    // How far behind the wall clock the silence filler keeps the produced timeline. Frames are scheduled at (their position + the configured delay), so this must stay
    // well below the smallest delay offered (5 ms..5 s, typically 75-750 ms): with 100 ms every silent frame arrived ~25 ms late at a 75 ms delay and the receiver
    // compensated by playing everything later. The first sound after silence is caught up exactly in OnData, so a small headroom costs nothing.
    private static readonly TimeSpan FillHeadroom = TimeSpan.FromMilliseconds(30);

    private readonly FrameBuffer _buffer;
    private readonly object _lock = new();
    private readonly FrameAssembler _assembler;
    private readonly ICaptureBackend _backend;
    private readonly CaptureWatchOptions _w;
    private readonly SemaphoreSlim _restart = new(0, int.MaxValue);
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private CancellationTokenSource? _cts;
    private Task? _worker;
    private string? _requestedId;
    private volatile string? _currentId;
    private TimeSpan _lastData, _epoch;
    private long _epochSamples;
    private int _signalPending;
    private bool _disposed;

    // liveness bookkeeping (written by the capture thread, read by anyone)
    private long _callbacks, _sessionCallbacks, _restarts;
    private long _lastCallbackTicks = -1, _lastDataTicks = -1, _downSinceTicks = -1;
    private long _maxGapTicks, _lateCallbacks;
    private volatile ICaptureSession? _active; // only the running session may feed the source: an abandoned (hung, torn-down) one can still call back
    private volatile string? _lastRestartReason;
    private volatile string? _problem;
    private long _lastLateLogTicks;
    private long _capturedPeak, _deafRestarts, _lastDeafRestartTicks;
    private double _lastCapturedPeak, _lastEndpointPeak = -1;

    /// <param name="eventDriven">Use WASAPI event-driven capture (data every ~10 ms) instead of NAudio's default 50 ms polling; falls back to polling if the device refuses it.</param>
    /// <param name="mmcss">Register the capture thread with MMCSS ("Pro Audio") on its first data callback.</param>
    public WasapiLoopbackSource(int bufferFrames = 512, bool eventDriven = true, bool mmcss = true, ICaptureBackend? backend = null, CaptureWatchOptions? watch = null)
    {
        _buffer = new FrameBuffer(bufferFrames);
        _assembler = new FrameAssembler(OnFrame, (uint)Random.Shared.NextInt64(0, uint.MaxValue));
        _w = watch ?? new CaptureWatchOptions();
        _backend = backend ?? new NAudioCaptureBackend(eventDriven, mmcss);
        _backend.Notification += OnNotification;
    }

    public AudioSourceState State { get; private set; } = AudioSourceState.Stopped;
    public AudioDeviceInfo? CurrentDevice { get; private set; }
    public long DroppedFrames => _buffer.DroppedFrames;
    public int QueuedFrames => _buffer.Count;
    /// <summary>Capture format of the current device (mix format), for diagnostics.</summary>
    public string? CaptureFormatDescription { get; private set; }
    public event EventHandler? FramesAvailable;
    public event EventHandler<string>? StatusChanged;
    public event EventHandler<string>? Diagnostic;

    public bool TryRead(out AudioFrame frame) => _buffer.TryRead(out frame);
    public ValueTask<AudioFrame> ReadAsync(CancellationToken ct = default) => _buffer.ReadAsync(ct);

    private static TimeSpan FromTicks(long ticks) => TimeSpan.FromSeconds(ticks / (double)Stopwatch.Frequency);
    private double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    public AudioSourceHealth Health
    {
        get
        {
            long now = Stopwatch.GetTimestamp();
            long cb = Interlocked.Read(ref _lastCallbackTicks), dt = Interlocked.Read(ref _lastDataTicks), down = Interlocked.Read(ref _downSinceTicks);
            return new AudioSourceHealth
            {
                CallbackAgeMs = cb < 0 ? -1 : Ms(now - cb),
                DataAgeMs = dt < 0 ? -1 : Ms(now - dt),
                Callbacks = Interlocked.Read(ref _callbacks),
                Restarts = Interlocked.Read(ref _restarts),
                LateCallbacks = Interlocked.Read(ref _lateCallbacks),
                LastRestartReason = _lastRestartReason,
                DownMs = down < 0 ? 0 : Ms(now - down),
                Problem = _problem,
                CapturedPeak = _lastCapturedPeak, EndpointPeak = _lastEndpointPeak, DeafRestarts = Interlocked.Read(ref _deafRestarts),
            };
        }
    }

    /// <summary>Longest gap between two device callbacks since the last call (ms), and how many exceeded 120 ms.</summary>
    public double TakeMaxCallbackGapMs() => Ms(Interlocked.Exchange(ref _maxGapTicks, 0));
    public long LateCallbacks => Interlocked.Read(ref _lateCallbacks);

    public void Start(string? deviceId = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Stop();
        _requestedId = deviceId;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        Interlocked.Exchange(ref _downSinceTicks, Stopwatch.GetTimestamp());
        _worker = Task.Factory.StartNew(() => Supervise(ct), ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    public void Stop()
    {
        var cts = _cts; var worker = _worker;
        if (cts == null) return;
        cts.Cancel();
        try { worker?.Wait(_w.TeardownTimeout + TimeSpan.FromSeconds(1)); } catch (AggregateException) { }
        cts.Dispose();
        _cts = null; _worker = null;
        SetState(AudioSourceState.Stopped, null, "stopped");
    }

    private void Supervise(CancellationToken ct)
    {
        int failures = 0;
        long failingSince = 0;
        while (!ct.IsCancellationRequested)
        {
            CaptureEndpoint? ep = null;
            string why = "";
            try
            {
                string? id = _requestedId ?? _backend.GetDefaultRenderId();
                if (id == null) why = "there is no output device";
                else
                {
                    ep = _backend.GetEndpoint(id);
                    if (ep == null) why = "device not present";
                    else if (!ep.Active) { why = "device not active"; ep = null; }
                }
            }
            catch (Exception ex) { why = ex.Message.Trim(); ep = null; }

            if (ep == null)
            {
                NoteDown(why, ref failures, ref failingSince);
                SetState(AudioSourceState.WaitingForDevice, null, $"waiting for device ({why})");
                WaitRestart(ct, _w.RetryDelay);
                continue;
            }

            bool ran = false;
            try { ran = RunCapture(ep, ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _problem = "capture failed: " + ex.Message.Trim();
                SetState(AudioSourceState.WaitingForDevice, null, $"capture failed ({ex.Message.Trim()})");
                WaitRestart(ct, _w.RetryDelay);
            }
            if (ran) { failures = 0; failingSince = 0; }
            else NoteDown(_problem ?? "capture could not start", ref failures, ref failingSince);
            if (!ct.IsCancellationRequested) WaitRestart(ct, _w.RestartPause);
        }
    }

    /// <summary>Counts consecutive failures; after <see cref="CaptureWatchOptions.ResetBackendAfter"/> asks the backend to rebuild its enumerator.</summary>
    private void NoteDown(string why, ref int failures, ref long failingSince)
    {
        _problem = why;
        Interlocked.CompareExchange(ref _downSinceTicks, Stopwatch.GetTimestamp(), -1);
        long now = Stopwatch.GetTimestamp();
        if (failures++ == 0) failingSince = now;
        if (TimeSpan.FromTicks((now - failingSince) * TimeSpan.TicksPerSecond / Stopwatch.Frequency) >= _w.ResetBackendAfter)
        {
            failingSince = now;
            RaiseDiagnostic($"no working output for {_w.ResetBackendAfter.TotalSeconds:0} s ({why}); re-creating the audio device enumerator");
            try { _backend.Reset(); } catch (Exception ex) { RaiseDiagnostic("enumerator reset failed: " + ex.Message.Trim()); }
        }
    }

    /// <summary>Runs one capture until it ends. Returns true when the capture really ran (so the failure streak resets).</summary>
    private bool RunCapture(CaptureEndpoint ep, CancellationToken ct)
    {
        using var stopped = new ManualResetEventSlim();
        Exception? error = null;
        ICaptureSession session;
        try { session = _backend.Open(ep.Id); }
        catch (Exception ex)
        {
            _problem = $"cannot open device ({ex.Message.Trim()})";
            SetState(AudioSourceState.WaitingForDevice, null, _problem);
            WaitRestart(ct, _w.RetryDelay);
            return false;
        }

        string reason = "stopped";
        bool started = false;
        try
        {
            var fmt = session.Format;
            CaptureFormatDescription = session.FormatText;
            session.Data += data => { if (ReferenceEquals(_active, session)) OnCallback(data, fmt); };
            session.Stopped += e => { if (ReferenceEquals(_active, session)) { error = e; stopped.Set(); } };
            _active = session;
            while (_restart.Wait(0)) { } // drop stale restart requests
            lock (_lock) { _lastData = _epoch = _clock.Elapsed; _epochSamples = _assembler.TotalSampleFrames; }
            Interlocked.Exchange(ref _sessionCallbacks, 0);
            Interlocked.Exchange(ref _lastCallbackTicks, -1);
            try { session.Start(); }
            catch (Exception ex)
            {
                _problem = $"cannot start capture ({ex.Message.Trim()})";
                SetState(AudioSourceState.WaitingForDevice, null, _problem);
                WaitRestart(ct, _w.RetryDelay);
                return false;
            }
            started = true;
            _currentId = ep.Id;
            _problem = null;
            Interlocked.Exchange(ref _downSinceTicks, -1);
            bool follow = _requestedId == null;
            SetState(AudioSourceState.Running, new AudioDeviceInfo(ep.Id, ep.Name, follow), $"capturing '{ep.Name}' ({CaptureFormatDescription})");

            var nextPoll = _clock.Elapsed + _w.EndpointPoll;
            int deafPolls = 0;
            Interlocked.Exchange(ref _capturedPeak, 0);
            while (true)
            {
                if (ct.IsCancellationRequested) break;
                if (stopped.IsSet) { reason = error != null ? $"device lost ({error.Message.Trim()})" : "capture ended"; break; }
                bool changed;
                try { changed = _restart.Wait(_w.Tick, ct); } catch (OperationCanceledException) { break; }
                if (changed) { reason = "device change"; break; }
                FillGap();

                var now = _clock.Elapsed;
                // Read the count BEFORE the timestamp: a callback sets the timestamp first, then bumps the count, so this order can never pair "has called back" with a stale timestamp.
                long cbs = Interlocked.Read(ref _sessionCallbacks), lastCb = Interlocked.Read(ref _lastCallbackTicks);
                var stall = CaptureLiveness.Stall(FromTicks(Stopwatch.GetTimestamp()), lastCb < 0 ? 0 : cbs, FromTicks(Math.Max(0, lastCb)), _w.CallbackStall);
                if (stall != null) { reason = stall; break; }
                if (now >= nextPoll)
                {
                    nextPoll = now + _w.EndpointPoll;
                    string? bad;
                    try
                    {
                        var cur = _backend.GetEndpoint(ep.Id);
                        bad = CaptureLiveness.Endpoint(follow, ep.Id, follow ? _backend.GetDefaultRenderId() : null, cur);
                    }
                    catch (Exception ex) { bad = "audio system not answering: " + ex.Message.Trim(); }
                    if (bad != null) { reason = bad; break; }
                    // meter vs capture: the endpoint is rendering but we hear nothing
                    double? meter = null; try { meter = _backend.GetEndpointPeak(ep.Id); } catch { }
                    double cap = Interlocked.Exchange(ref _capturedPeak, 0) / 32768.0;
                    _lastCapturedPeak = cap; _lastEndpointPeak = meter ?? -1;
                    if (meter is double m && m > _w.DeafMeterThreshold && cap <= 4 / 32768.0) deafPolls++; else deafPolls = 0;
                    if (deafPolls * _w.EndpointPoll >= _w.DeafAfter)
                    {
                        deafPolls = 0;
                        long nowT = Stopwatch.GetTimestamp(), lastT = Interlocked.Read(ref _lastDeafRestartTicks);
                        if (lastT == 0 || Ms(nowT - lastT) >= _w.DeafRestartMinInterval.TotalMilliseconds)
                        {
                            Interlocked.Exchange(ref _lastDeafRestartTicks, nowT); Interlocked.Increment(ref _deafRestarts);
                            reason = $"capture is deaf: the output device meter shows signal ({meter:0.###}) but nothing was captured for {_w.DeafAfter.TotalSeconds:0} s"; break;
                        }
                    }
                }
            }
        }
        finally
        {
            _currentId = null;
            _active = null;
            Teardown(session, started && !stopped.IsSet);
        }
        if (!ct.IsCancellationRequested)
        {
            Interlocked.Increment(ref _restarts); _lastRestartReason = reason; _problem = reason;
            Interlocked.CompareExchange(ref _downSinceTicks, Stopwatch.GetTimestamp(), -1);
            SetState(AudioSourceState.WaitingForDevice, null, $"restarting: {reason}");
        }
        return started;
    }

    /// <summary>Closes the capture without ever blocking the supervisor on a wedged driver.</summary>
    private void Teardown(ICaptureSession session, bool stopFirst)
    {
        var t = Task.Run(() =>
        {
            if (stopFirst) { try { session.Stop(); } catch { } }
            try { session.Dispose(); } catch { }
        });
        try { if (!t.Wait(_w.TeardownTimeout)) RaiseDiagnostic($"closing the capture did not finish within {_w.TeardownTimeout.TotalSeconds:0} s; abandoning it (driver stuck?)"); } catch { }
    }

    private void OnCallback(ReadOnlySpan<byte> data, PcmInputFormat fmt)
    {
        // Runs on the device's capture thread: never throw, never block.
        long now = Stopwatch.GetTimestamp();
        long prev = Interlocked.Exchange(ref _lastCallbackTicks, now);
        Interlocked.Increment(ref _callbacks); Interlocked.Increment(ref _sessionCallbacks);
        if (!data.IsEmpty) Interlocked.Exchange(ref _lastDataTicks, now);
        if (prev >= 0)
        {
            long gap = now - prev;
            long cur;
            while (gap > (cur = Interlocked.Read(ref _maxGapTicks)) && Interlocked.CompareExchange(ref _maxGapTicks, gap, cur) != cur) { }
            if (Ms(gap) > 120)
            {
                Interlocked.Increment(ref _lateCallbacks);
                if (Ms(now - Interlocked.Read(ref _lastLateLogTicks)) > 30_000)
                {
                    Interlocked.Exchange(ref _lastLateLogTicks, now);
                    RaiseDiagnostic($"capture callbacks were {Ms(gap):0} ms apart (expected ~10 ms): the device or driver stalled; {Interlocked.Read(ref _lateCallbacks)} such gaps so far");
                }
            }
        }
        OnData(data, fmt);
    }

    private void OnData(ReadOnlySpan<byte> data, PcmInputFormat fmt)
    {
        // Runs on the capture thread: an exception here would take the whole process down.
        // While nothing plays, the event-driven loopback keeps firing with EMPTY buffers. Those are not audio: treating them as data kept
        // _lastData fresh, so FillGap never bridged the silence and the receiver was starved (no frames at all) until sound returned.
        if (data.IsEmpty) return;
        try
        {
            lock (_lock)
            {
                var now = _clock.Elapsed;
                if (now - _lastData > GapThreshold)
                {
                    // First data after a silent stretch. FillGap keeps the produced timeline FillHeadroom behind the wall clock, and without
                    // this catch-up the real audio would inherit that lag for good: its RTP timestamps would be ~100 ms early, i.e. the
                    // receiver would get it ~100 ms less ahead of its play time than the configured delay (fatal for a 0.1 s delay).
                    long chunk = (long)(data.Length / fmt.BlockAlign) * AudioFormat.SampleRate / fmt.SampleRate;
                    long target = _epochSamples + (long)((now - _epoch).TotalSeconds * AudioFormat.SampleRate) - chunk;
                    long missing = target - _assembler.TotalSampleFrames;
                    if (missing > 0 && missing <= MaxFill.TotalSeconds * AudioFormat.SampleRate) _assembler.PushSilence((int)missing);
                }
                _assembler.Push(data, fmt);
                _lastData = _clock.Elapsed;
            }
            Signal();
        }
        catch (Exception ex) { SetState(State, CurrentDevice, $"capture data error ({ex.Message.Trim()})"); }
    }

    /// <summary>Longest silence the gap filler bridges sample by sample; beyond it (system sleep, stalled worker) the clock reference is re-based instead.</summary>
    private static readonly TimeSpan MaxFill = TimeSpan.FromSeconds(2);

    /// <summary>
    /// When the loopback has been silent for a while, top the timeline up with digital silence so produced
    /// samples keep pace with the wall clock (RTP timestamps must advance in real time).
    /// </summary>
    private void FillGap()
    {
        lock (_lock)
        {
            var now = _clock.Elapsed;
            if (now - _lastData > GapThreshold)
            {
                long target = _epochSamples + (long)((now - _epoch - FillHeadroom).TotalSeconds * AudioFormat.SampleRate);
                long missing = target - _assembler.TotalSampleFrames;
                if (missing > MaxFill.TotalSeconds * AudioFormat.SampleRate)
                {
                    // E.g. the PC slept for hours: do not synthesise millions of silent frames in one go; restart the reference at "now".
                    _epoch = now; _epochSamples = _assembler.TotalSampleFrames;
                }
                else if (missing > 0) _assembler.PushSilence((int)missing);
            }
        }
        Signal();
    }

    private void OnFrame(AudioFrame f)
    {
        if (f.Peak > 0) { long cur; while (f.Peak > (cur = Interlocked.Read(ref _capturedPeak)) && Interlocked.CompareExchange(ref _capturedPeak, f.Peak, cur) != cur) { } }
        _buffer.Write(f);
        Interlocked.Exchange(ref _signalPending, 1);
    }

    private void Signal()
    {
        if (Interlocked.Exchange(ref _signalPending, 0) == 1)
        {
            try { FramesAvailable?.Invoke(this, EventArgs.Empty); } catch { }
        }
    }

    private void WaitRestart(CancellationToken ct, TimeSpan timeout)
    {
        try { _restart.Wait(timeout, ct); } catch (OperationCanceledException) { }
    }

    private void SetState(AudioSourceState state, AudioDeviceInfo? dev, string message)
    {
        State = state; CurrentDevice = dev;
        try { StatusChanged?.Invoke(this, message); } catch { /* a subscriber must not kill the capture threads */ }
    }

    private void RaiseDiagnostic(string message)
    {
        try { Diagnostic?.Invoke(this, message); } catch { }
    }

    // --- device notifications: COM threads, only log and signal the supervisor ---
    private void OnNotification(DeviceNotification n)
    {
        RaiseDiagnostic("audio device event: " + n.Detail);
        var cur = _currentId;
        switch (n.Kind)
        {
            case DeviceNotificationKind.DefaultChanged:
                if (_requestedId == null && (cur == null ? State == AudioSourceState.WaitingForDevice : cur != n.DeviceId)) _restart.Release();
                break;
            case DeviceNotificationKind.StateChanged:
                if (n.DeviceId == cur || State == AudioSourceState.WaitingForDevice) _restart.Release();
                break;
            case DeviceNotificationKind.Added:
                if (State == AudioSourceState.WaitingForDevice) _restart.Release();
                break;
            case DeviceNotificationKind.Removed:
                if (n.DeviceId == cur) _restart.Release();
                break;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        Stop();
        _disposed = true;
        try { _backend.Notification -= OnNotification; _backend.Dispose(); } catch { }
        _buffer.Complete();
    }
}
