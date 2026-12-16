using Kolonka.Audio;
using Kolonka.Audio.Encoding;
using Kolonka.AppCore.Settings;
using Kolonka.Core.Discovery;
using Kolonka.Core.Streaming;

namespace Kolonka.AppCore.Services;

/// <summary>
/// Real <see cref="IReceiverService"/>: owns one <see cref="StreamGroup"/> plus the capture source and the encode/send pump.
/// The group, the capture and the pump exist only while at least one receiver is connected (no wasted capture).
/// </summary>
public sealed class ReceiverService : IReceiverService
{
    private sealed record Member(AirPlayDevice Device, double Volume, double OffsetMs);

    private readonly Action<string> _log;
    private readonly Func<string?, IAudioSource> _sourceFactory;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Member> _members = new(); // read from the UI thread without _lock (volume/offset)

    private AudioOptions _options = new(null, AppSettings.DefaultLatencySeconds, SilenceMode.KeepStreaming, 30);
    private double _master = 1.0;
    private StreamGroup? _group;
    private IAudioSource? _source;
    private CancellationTokenSource? _pumpCts;
    private Task? _pump;
    private AudioOptions _live; // read by the pump without locking
    private bool _disposed;
    private long _lastFrameTick, _framesPumped, _watchdogRestarts, _lastWatchdogRestartTick;
    private Timer? _watchdog;
    /// <summary>No frame for this long while the source claims to run = stuck capture/pump: restart it.</summary>
    public TimeSpan WatchdogStall { get; set; } = TimeSpan.FromSeconds(10);
    public TimeSpan WatchdogInterval { get; set; } = TimeSpan.FromSeconds(3);
    public long WatchdogRestarts => Interlocked.Read(ref _watchdogRestarts);

    // ---- latency-drift guard ----
    /// <summary>More queued capture frames than this (8 ms each) means the pump stalled; the stale backlog is dropped instead of being sent late as a burst.</summary>
    public int MaxBacklogFrames { get; set; } = 25;
    /// <summary>Sound older than the configured delay plus this (ms) is dropped from a backlog; younger sound is always sent.</summary>
    public double SoundBacklogSlackMs { get; set; } = 500;
    /// <summary>After a stall, a stream this far behind the clock (ms) is re-anchored to it.</summary>
    public double SnapBehindMs { get; set; } = 60;
    private long _lastGateLogTick, _gateSkipped, _soundPumped, _lastSnd, _lastPk, _sendStallRebuilds;
    private DateTime _stuckSince;
    /// <summary>Sound frames keep entering the pipeline but no packet reaches any receiver for this long: reconnect the receivers.</summary>
    public TimeSpan SendStallAfter { get; set; } = TimeSpan.FromSeconds(6);
    public long SendStallRebuilds => Interlocked.Read(ref _sendStallRebuilds);
    private long _silentBacklogDropped, _soundBacklogDropped, _stallBursts, _snaps;
    public long SoundBacklogDropped => Interlocked.Read(ref _soundBacklogDropped);
    public long SilentBacklogDropped => Interlocked.Read(ref _silentBacklogDropped);
    /// <summary>Stream ahead of the clock by more than this (ms) is logged as a warning.</summary>
    public double LeadWarnMs { get; set; } = 100;
    /// <summary>Ahead by more than this (ms) for <see cref="LeadResyncAfter"/> without recovering through silent frames: rebuild the group (like toggling the speaker, ~2 s gap).</summary>
    public double LeadResyncMs { get; set; } = 500;
    public TimeSpan LeadResyncAfter { get; set; } = TimeSpan.FromSeconds(60);
    private long _backlogDropped, _backlogEvents, _leadSinceTick, _lastLeadWarnTick, _leadResyncs;
    public long BacklogDropped => Interlocked.Read(ref _backlogDropped);
    public long LeadResyncs => Interlocked.Read(ref _leadResyncs);

    // ---- end-to-end supervision (capture / receivers / resume) ----
    /// <summary>Clock of the supervisor (tests inject a fake one).</summary>
    public Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;
    /// <summary>The capture has been without a working device for this long: report "Capture lost".</summary>
    public TimeSpan CaptureLostAfter { get; set; } = TimeSpan.FromSeconds(3);
    /// <summary>...and for this long: throw the whole capture source away and build a new one (fresh enumerator), with backoff.</summary>
    public TimeSpan CaptureRebuildAfter { get; set; } = TimeSpan.FromSeconds(15);
    /// <summary>The device reports "alive" but has not called back for this long (the source's own stall detector missed it).</summary>
    public TimeSpan CaptureDeviceDeadAfter { get; set; } = TimeSpan.FromSeconds(8);
    /// <summary>A connected receiver that has not answered a feedback poll (every 2 s) for this long is "not responding".</summary>
    public TimeSpan ReceiverSilence { get; set; } = TimeSpan.FromSeconds(10);
    /// <summary>...and after this long in that state the receiver is reconnected by the engine itself.</summary>
    public TimeSpan ReceiverRebuildAfter { get; set; } = TimeSpan.FromSeconds(20);
    /// <summary>The supervisor itself did not run for this long: the process was frozen or the PC slept without telling us (modern standby).</summary>
    public TimeSpan JumpThreshold { get; set; } = TimeSpan.FromSeconds(20);
    /// <summary>After a wake hint the receivers get this long to come back before they are judged.</summary>
    public TimeSpan WakeSettle { get; set; } = TimeSpan.FromSeconds(3);
    /// <summary>Wake hints closer together than this do not rebuild the capture again.</summary>
    public TimeSpan WakeRebuildMinInterval { get; set; } = TimeSpan.FromSeconds(20);
    private readonly SemaphoreSlim _superviseGate = new(1, 1);
    private DateTime _lastEval, _capBadSince, _rxBadSince, _nextCapRebuild, _nextRxRebuild, _wakeCheckAt, _lastWakeRebuild;
    private TimeSpan _capBackoff = TimeSpan.FromSeconds(15), _rxBackoff = TimeSpan.FromSeconds(20);
    private string? _wakeReason, _lastSystemEvent;
    private DateTime _lastSystemEventAt;
    private long _pausedTick, _captureRebuilds, _receiverRebuilds, _wakeRebuilds, _jumps;
    private EngineHealth _health = EngineHealth.Idle;
    public EngineHealth Health => _health;
    public event Action<EngineHealth>? HealthChanged;
    public long CaptureRebuilds => Interlocked.Read(ref _captureRebuilds);
    public long ReceiverRebuilds => Interlocked.Read(ref _receiverRebuilds);
    public long WakeRebuilds => Interlocked.Read(ref _wakeRebuilds);

    public event Action<ReceiverStatus, string>? ReceiverChanged;
    /// <summary>Never raised: the engine keeps a speaker whose reconnect failed and retries it.</summary>
    public event Action<string, string>? DeviceFailed { add { } remove { } }
    public event Action<string>? AudioStatus;

    public bool IsCapturing => _source != null;
    private volatile float _level;
    public double CaptureLevel => _source != null ? _level : 0;

    private readonly ReceiverLinkFactory? _linkFactory;

    private readonly PumpTuning _tuning;
    /// <summary>Diagnostics: the live group (null while no receiver is connected).</summary>
    public StreamGroup? Group => _group;
    /// <summary>Diagnostics: the capture source in use (null while idle).</summary>
    public IAudioSource? Source => _source;

    public ReceiverService(Action<string>? log = null, Func<string?, IAudioSource>? sourceFactory = null, ReceiverLinkFactory? linkFactory = null, PumpTuning? tuning = null)
    {
        _log = log ?? (_ => { });
        _live = _options;
        _sourceFactory = sourceFactory ?? DefaultSourceFactory;
        _linkFactory = linkFactory;
        _tuning = tuning ?? PumpTuning.Default;
    }

    public static IAudioSource DefaultSourceFactory(string? id) =>
        id == ToneSource.SourceId ? new ToneSource() : new WasapiLoopbackSource();

    public IReadOnlyList<ReceiverStatus> GetStatus() => _group?.GetStatus() ?? Array.Empty<ReceiverStatus>();

    public void UpdateDevice(AirPlayDevice device)
    {
        var key = StreamGroup.KeyOf(device);
        if (_members.TryGetValue(key, out var m)) _members[key] = m with { Device = device };
        _group?.UpdateDevice(device);
    }

    public async Task<ReceiverStatus> ConnectAsync(AirPlayDevice device, double volume, double offsetMs, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            bool created = EnsureRunning();
            try
            {
                var st = await _group!.AddDeviceAsync(device, volume, offsetMs, ct).ConfigureAwait(false);
                _members[st.Key] = new Member(device, volume, offsetMs);
                return st;
            }
            catch
            {
                if (created || _members.Count == 0) await StopAllAsync().ConfigureAwait(false);
                throw;
            }
        }
        finally { _lock.Release(); }
    }

    public async Task DisconnectAsync(string key)
    {
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_group != null) await _group.RemoveDeviceAsync(key).ConfigureAwait(false);
            _members.TryRemove(key, out _);
            if (_members.Count == 0) await StopAllAsync().ConfigureAwait(false);
        }
        finally { _lock.Release(); }
    }

    public async Task SetVolumeAsync(string key, double volume)
    {
        if (_members.TryGetValue(key, out var m)) _members[key] = m with { Volume = volume };
        if (_group != null && _members.ContainsKey(key) && InGroup(key)) await _group.SetVolumeAsync(key, volume).ConfigureAwait(false);
    }

    /// <summary>False for a member that waits for the supervisor's next reconnect attempt (it has no link in the group).</summary>
    private bool InGroup(string key) => _group?.GetStatus().Any(s => s.Key == key) == true;

    public async Task SetMasterVolumeAsync(double volume)
    {
        _master = volume;
        if (_group != null) await _group.SetMasterVolumeAsync(volume).ConfigureAwait(false);
    }

    public void SetOffsetMs(string key, double ms)
    {
        if (_members.TryGetValue(key, out var m)) _members[key] = m with { OffsetMs = ms };
        if (_group != null && _members.ContainsKey(key) && InGroup(key)) _group.SetLatencyOffsetMs(key, ms);
    }

    public async Task ConfigureAsync(AudioOptions options)
    {
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            var old = _options;
            _options = options;
            _live = options; // silence settings apply immediately
            if (_group == null) return;
            if (Math.Abs(old.LatencySeconds - options.LatencySeconds) > 1e-6)
            {
                // The latency is fixed for a group's lifetime: rebuild it and reconnect everybody.
                await RebuildGroupAsync($"latency changed to {options.LatencySeconds:0.##}s").ConfigureAwait(false);
            }
            else if (old.SourceDeviceId != options.SourceDeviceId)
            {
                RestartSource();
            }
        }
        finally { _lock.Release(); }
    }

    // ---- lifecycle (call with _lock held) ----

    /// <summary>Tears the group down (fresh timeline) and reconnects every member: what toggling the speakers off and on does. Call with _lock held.</summary>
    private async Task RebuildGroupAsync(string reason)
    {
        var members = _members.ToList();
        _log($"{reason}: reconnecting {members.Count} receiver(s)");
        await StopAllAsync().ConfigureAwait(false);
        _members.Clear();
        foreach (var (key, m) in members)
        {
            try
            {
                EnsureRunning();
                var st = await _group!.AddDeviceAsync(m.Device, m.Volume, m.OffsetMs).ConfigureAwait(false);
                _members[st.Key] = m;
            }
            catch (Exception ex)
            {
                // Keep the member: the supervisor sees a member without a link and retries with backoff.
                _log($"reconnect after {reason} failed (will retry): {ex.Message}");
                _members[key] = m;
            }
        }
    }

    /// <summary>Creates group, capture and pump if they do not exist. Returns true when this call created them.</summary>
    private bool EnsureRunning()
    {
        if (_group != null) return false;
        var group = new StreamGroup(new StreamGroupOptions { LatencySeconds = _options.LatencySeconds, LinkFactory = _linkFactory }, _log);
        group.ReceiverChanged += (st, why) => ReceiverChanged?.Invoke(st, why);
        group.SetMasterVolumeAsync(_master).GetAwaiter().GetResult();
        _group = group;
        try { StartSource(); }
        catch { _watchdog?.Dispose(); _watchdog = null; _group = null; group.DisposeAsync().AsTask().GetAwaiter().GetResult(); throw; }
        return true;
    }

    private void StartSource()
    {
        // The timer exists before the source: if creating the source fails, the supervisor still runs and retries.
        _watchdog?.Dispose();
        _lastEval = Clock(); _capBadSince = default; _rxBadSince = default;
        _watchdog = new Timer(_ => { var s = _source; if (s != null) WatchdogTick(s); _ = SuperviseAsync(); }, null, WatchdogInterval, WatchdogInterval);
        var src = _sourceFactory(_options.SourceDeviceId);
        src.StatusChanged += (_, msg) => { _log("audio: " + msg); AudioStatus?.Invoke(msg); };
        src.Diagnostic += (_, msg) => _log("audio: " + msg);
        try { src.Start(_options.SourceDeviceId == ToneSource.SourceId ? null : _options.SourceDeviceId); }
        catch { src.Dispose(); throw; }
        _source = src;
        Volatile.Write(ref _lastFrameTick, Environment.TickCount64);
        _pumpCts = new CancellationTokenSource();
        var grp = _group!; var tok = _pumpCts.Token;
        _pump = _tuning.DedicatedThread ? StartDedicatedPump(src, grp, tok) : Task.Run(() => PumpAsync(src, grp, tok));
        _log($"capture started ({(_options.SourceDeviceId ?? "default output")})");
    }

    private async Task StopSourceAsync()
    {
        var cts = _pumpCts; var pump = _pump; var src = _source;
        _pumpCts = null; _pump = null; _source = null;
        _watchdog?.Dispose(); _watchdog = null;
        cts?.Cancel();
        if (pump != null)
        {
            // Bounded: a pump stuck in a blocking call must not freeze the whole service (it exits by itself once cancelled and unblocked).
            try { await pump.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
            catch (TimeoutException) { _log("audio pump did not stop within 3 s; abandoning it"); }
            catch { }
        }
        cts?.Dispose();
        if (src != null) { try { src.Dispose(); } catch (Exception ex) { _log("source dispose: " + ex.Message); } _log("capture stopped"); }
    }

    private void RestartSource()
    {
        StopSourceAsync().GetAwaiter().GetResult();
        StartSource();
    }

    private async Task StopAllAsync()
    {
        await StopSourceAsync().ConfigureAwait(false);
        var g = _group; _group = null;
        if (g != null) { try { await g.DisposeAsync().ConfigureAwait(false); } catch (Exception ex) { _log("group dispose: " + ex.Message); } }
    }

    private sealed class PumpState
    {
        public AlacVerbatimEncoder Encoder = new();
        public byte[] Buf;
        public AudioOptions? Seen;
        public SilenceDetector? Detector;
        public int FramesSinceLog, PeakSinceLog;
        public bool GateClosed;
        public PumpState() { Buf = new byte[Encoder.MaxEncodedSize]; }
    }

    /// <summary>Encodes and sends one captured frame (silence handling, level meter, 5 s level log).</summary>
    private void HandleFrame(PumpState st, AudioFrame frame, StreamGroup group)
    {
        // A stalled pump leaves seconds of captured audio queued. Sending it as a burst makes the stream run AHEAD of the clock for good (the
        // receiver then holds the audio that much longer: "sound is late until I reconnect"). Drop the stale backlog, keep the newest few frames.
        var q = _source;
        if (q != null)
        {
            int depth = q.QueuedFrames;
            if (depth > MaxBacklogFrames)
            {
                // Digital silence is free to drop (its time is accounted for); SOUND is only dropped when it is so old that the receiver would discard it
                // anyway (older than the configured delay + 0.5 s). A normal 200-300 ms stall keeps every sound frame and is caught up by the burst + SnapIfBehind.
                int hard = (int)((_options.LatencySeconds * 1000 + SoundBacklogSlackMs) / 8);
                bool dropIt = frame.IsSilent || depth > hard;
                if (dropIt)
                {
                    if (frame.IsSilent) Interlocked.Increment(ref _silentBacklogDropped); else Interlocked.Increment(ref _soundBacklogDropped);
                    Interlocked.Increment(ref _backlogDropped);
                    group.Timeline.Advance(1); // that frame's time has passed: the frames that follow keep their real capture time
                    if (Interlocked.Increment(ref _backlogEvents) <= 20 || _backlogEvents % 50 == 0)
                        _log($"audio pump fell behind: queue {depth} frames ({depth * 8} ms); dropping {(frame.IsSilent ? "silent" : "SOUND")} frames (sound dropped so far {Interlocked.Read(ref _soundBacklogDropped)}, silent {Interlocked.Read(ref _silentBacklogDropped)}) (capture: {(q.Health.CallbackAgeMs < 0 ? "no callbacks yet" : $"last device callback {q.Health.CallbackAgeMs:0} ms ago")}, late callbacks so far {q.Health.LateCallbacks}, thread pool pending {ThreadPool.PendingWorkItemCount}, gen2 GCs {GC.CollectionCount(2)})");
                    return;
                }
                if (Interlocked.Increment(ref _stallBursts) <= 20)
                    _log($"audio pump fell behind by {depth * 8} ms; sending the queued sound as a burst and re-anchoring the timeline (capture: {(q.Health.CallbackAgeMs < 0 ? "no callbacks yet" : $"last device callback {q.Health.CallbackAgeMs:0} ms ago")}, late callbacks {q.Health.LateCallbacks}, thread pool pending {ThreadPool.PendingWorkItemCount}, gen2 GCs {GC.CollectionCount(2)})");
            }
            else if (depth <= 2 && group.Timeline.SnapIfBehind(SnapBehindMs, out double snapped))
            {
                Interlocked.Increment(ref _snaps);
                if (Interlocked.Read(ref _snaps) <= 20) _log($"timeline was {snapped:0} ms behind the clock after a stall; re-anchored");
            }
        }
        Volatile.Write(ref _lastFrameTick, Environment.TickCount64); _framesPumped++;
        _level = (float)Math.Max(frame.PeakLevel, _level * 0.98); // slow decay so a meter sees short peaks
        st.PeakSinceLog = Math.Max(st.PeakSinceLog, frame.Peak);
        if (++st.FramesSinceLog >= 625) // ~5 s
        {
            _log($"capture level: peak {(st.PeakSinceLog <= 0 ? double.NegativeInfinity : 20 * Math.Log10(st.PeakSinceLog / 32768.0)):0.0} dBFS over 5 s");
            st.FramesSinceLog = 0; st.PeakSinceLog = 0;
        }
        var o = _live;
        if (o.Silence == SilenceMode.PauseWhenSilent)
        {
            if (!ReferenceEquals(o, st.Seen) || st.Detector == null) { st.Detector = new SilenceDetector(TimeSpan.FromSeconds(o.SilenceTimeoutSeconds)); st.Seen = o; }
            bool idle = st.Detector.Observe(frame);
            if (idle != st.GateClosed)
            {
                st.GateClosed = idle;
                long gt = Environment.TickCount64;
                if (gt - _lastGateLogTick > 2000) { _lastGateLogTick = gt; _log(idle ? "silence gate closed: nothing played for " + o.SilenceTimeoutSeconds + " s, pausing the stream" : "silence gate opened: sound is back, streaming again"); }
            }
            if (idle) { Interlocked.Increment(ref _gateSkipped); Volatile.Write(ref _pausedTick, Environment.TickCount64); return; } // idle: skip; the shared timeline resyncs to the clock when sound returns
        }
        else st.Detector = null;
        if (!frame.IsSilent) Interlocked.Increment(ref _soundPumped);
        int n = st.Encoder.Encode(frame.Pcm, st.Buf);
        group.SendFrame(st.Buf.AsSpan(0, n), frame.IsSilent);
    }

    /// <summary>Timer thread: a source that says Running but delivers nothing is restarted (at most once per 30 s so a dead driver cannot cause a restart storm).</summary>
    private void WatchdogTick(IAudioSource src)
    {
        try
        {
            if (!ReferenceEquals(src, _source) || src.State != AudioSourceState.Running) return; // no device is not a hang: the source reports it itself
            long now = Environment.TickCount64;
            LeadGuard(now, src);
            if (now - Volatile.Read(ref _lastFrameTick) < WatchdogStall.TotalMilliseconds) return;
            if (_lastWatchdogRestartTick != 0 && now - _lastWatchdogRestartTick < 30_000) return;
            _lastWatchdogRestartTick = now;
            Interlocked.Increment(ref _watchdogRestarts);
            _log($"watchdog: no audio frames for {(now - Volatile.Read(ref _lastFrameTick)) / 1000.0:0.#} s while capture is running (frames so far {Interlocked.Read(ref _framesPumped)}, dropped {src.DroppedFrames}); restarting capture");
            _ = Task.Run(async () =>
            {
                if (!await _lock.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false)) return;
                try
                {
                    if (_disposed || !ReferenceEquals(src, _source)) return;
                    await StopSourceAsync().ConfigureAwait(false);
                    if (_group != null) StartSource();
                }
                catch (Exception ex) { _log("watchdog restart failed: " + ex.Message); }
                finally { _lock.Release(); }
            });
        }
        catch { /* timer callback must not throw */ }
    }

    /// <summary>Timer thread, every few seconds: measures how far the stream is ahead of the clock (= extra delay), warns, and as a last resort rebuilds the group.</summary>
    private void LeadGuard(long now, IAudioSource src)
    {
        var g = _group;
        if (g == null) { _leadSinceTick = 0; return; }
        double lead = g.Timeline.LeadMs;
        if (lead > LeadWarnMs && now - _lastLeadWarnTick > 60_000)
        {
            _lastLeadWarnTick = now;
            _log($"latency drift: the stream is {lead:0} ms ahead of the clock (extra delay on top of the configured {_options.LatencySeconds * 1000:0} ms); capture queue {src.QueuedFrames}, silent frames dropped so far to recover {g.Timeline.AheadSkipped}");
        }
        if (lead <= LeadResyncMs) { _leadSinceTick = 0; return; }
        if (_leadSinceTick == 0) { _leadSinceTick = now; return; }
        if (now - _leadSinceTick < LeadResyncAfter.TotalMilliseconds) return;
        _leadSinceTick = 0;
        Interlocked.Increment(ref _leadResyncs);
        _log($"latency drift: still {lead:0} ms ahead after {LeadResyncAfter.TotalSeconds:0} s (no silence to recover in); re-connecting the receivers to resynchronise");
        _ = Task.Run(async () =>
        {
            if (!await _lock.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false)) return;
            try { if (!_disposed && ReferenceEquals(g, _group)) await RebuildGroupAsync("latency drift").ConfigureAwait(false); }
            catch (Exception ex) { _log("resync failed: " + ex.Message); }
            finally { _lock.Release(); }
        });
    }

    // ---------------- end-to-end supervision ----------------

    /// <summary>The PC probably just woke up or came back; see <see cref="IReceiverService.NotifyWake"/>.</summary>
    public void NotifyWake(string reason)
    {
        if (_disposed || _group == null) return;
        _log($"wake event ({reason}): will rebuild the capture and check the receivers");
        _wakeReason = reason;
        _wakeCheckAt = Clock() + WakeSettle;
        _ = Task.Run(() => SuperviseAsync(wake: true));
    }

    public void NoteSystemEvent(string what) { _lastSystemEvent = what; _lastSystemEventAt = Clock(); }

    private void SetHealth(EngineHealth h)
    {
        var old = _health;
        if (old.State == h.State && old.Detail == h.Detail && old.UnresponsiveKeys.SequenceEqual(h.UnresponsiveKeys)) return;
        _health = h;
        if (old.State != h.State) _log($"engine state: {old.State} -> {h.State}" + (string.IsNullOrEmpty(h.Detail) ? "" : $" ({h.Detail})"));
        try { HealthChanged?.Invoke(h); } catch (Exception ex) { _log("HealthChanged handler: " + ex.Message); }
    }

    /// <summary>
    /// One supervision pass over every stage, judged on end-to-end progress and never on "the control connection is open":
    /// (0) did the supervisor itself stop running (process frozen / PC slept without a notification)? (1) is the capture device really delivering?
    /// (2) does every receiver still answer? Each failure is reported as a distinct <see cref="EngineState"/> and repaired without user action:
    /// the capture source is rebuilt (re-resolving the default output), a silent receiver is reconnected. Called by a timer; tests call it directly with a fake <see cref="Clock"/>.
    /// </summary>
    public async Task SuperviseAsync(bool wake = false)
    {
        if (!await _superviseGate.WaitAsync(0).ConfigureAwait(false)) return;
        try
        {
            var now = Clock();
            var src = _source; var grp = _group;
            if (_disposed || grp == null) { _lastEval = now; _capBadSince = _rxBadSince = default; SetHealth(EngineHealth.Idle); return; }
            if (src == null) { _lastEval = now; await RestoreSourceAsync(now).ConfigureAwait(false); return; } // an earlier rebuild could not create a capture

            // 0. a supervisor that did not run for a long time means the whole process was frozen: sockets and the capture device are suspect
            if (_lastEval != default && now - _lastEval > JumpThreshold)
            {
                Interlocked.Increment(ref _jumps);
                _log($"supervisor did not run for {(now - _lastEval).TotalSeconds:0} s (PC slept or the process was frozen without a notification); rebuilding capture and checking the receivers");
                wake = true; _wakeReason ??= "supervisor gap"; _wakeCheckAt = now + WakeSettle;
            }
            _lastEval = now;

            // wake: rebuild the capture unconditionally (cheap, ~300 ms) so a device bound before the display/sleep transition is re-resolved
            if (wake && now - _lastWakeRebuild >= WakeRebuildMinInterval)
            {
                _lastWakeRebuild = now;
                Interlocked.Increment(ref _wakeRebuilds);
                _log($"wake ({_wakeReason}): rebuilding the capture to re-resolve the default output device");
                await RebuildSourceAsync(src, "wake: " + _wakeReason).ConfigureAwait(false);
                src = _source; grp = _group;
                if (src == null || grp == null) return;
                _capBadSince = default;
            }

            // 1. capture
            var h = src.Health;
            string? capProblem = null;
            if (src.State == AudioSourceState.WaitingForDevice) capProblem = h.Problem ?? "no output device";
            else if (src.State == AudioSourceState.Running && h.CallbackAgeMs > CaptureDeviceDeadAfter.TotalMilliseconds)
                capProblem = $"the output device has not delivered anything for {h.CallbackAgeMs / 1000:0} s";
            if (capProblem != null)
            {
                if (_capBadSince == default) { _capBadSince = now; _log("capture problem: " + capProblem); }
                if (now - _capBadSince >= CaptureRebuildAfter && now >= _nextCapRebuild)
                {
                    _nextCapRebuild = now + _capBackoff;
                    _capBackoff = TimeSpan.FromTicks(Math.Min(_capBackoff.Ticks * 2, TimeSpan.FromSeconds(60).Ticks));
                    Interlocked.Increment(ref _captureRebuilds);
                    _log($"capture has been down for {(now - _capBadSince).TotalSeconds:0} s ({capProblem}); building a new capture source");
                    await RebuildSourceAsync(src, "capture down").ConfigureAwait(false);
                }
            }
            else if (_capBadSince != default)
            {
                _log($"capture recovered after {(now - _capBadSince).TotalSeconds:0.#} s");
                _capBadSince = default; _capBackoff = TimeSpan.FromSeconds(15);
            }

            // 2. receivers: judged on the answers to our feedback polls, not on the TCP state
            var silent = new List<string>();
            double limit = _wakeCheckAt != default && now < _wakeCheckAt + WakeSettle ? ReceiverSilence.TotalMilliseconds / 2 : ReceiverSilence.TotalMilliseconds;
            if (_wakeCheckAt != default && now < _wakeCheckAt) limit = double.MaxValue; // let the network come back first
            foreach (var s in (_group ?? grp).GetStatus())
                if (s.State == LinkState.Connected && s.Stats.Connected && s.Stats.FeedbackAgeMs > limit) silent.Add(s.Key);
            // members whose last reconnect failed have no link at all: same treatment, retried with backoff
            var linked = (_group ?? grp).GetStatus().Select(s => s.Key).ToHashSet();
            if (limit != double.MaxValue) silent.AddRange(_members.Keys.Where(k => !linked.Contains(k)));
            if (silent.Count > 0)
            {
                if (_rxBadSince == default) { _rxBadSince = now; _log($"{silent.Count} receiver(s) stopped answering although the connection looks open"); }
                bool wakeJudged = _wakeCheckAt != default && now >= _wakeCheckAt;
                if ((now - _rxBadSince >= ReceiverRebuildAfter || wakeJudged) && now >= _nextRxRebuild)
                {
                    _nextRxRebuild = now + _rxBackoff;
                    _rxBackoff = TimeSpan.FromTicks(Math.Min(_rxBackoff.Ticks * 2, TimeSpan.FromSeconds(120).Ticks));
                    foreach (var key in silent) { Interlocked.Increment(ref _receiverRebuilds); await ReconnectMemberAsync(key, wakeJudged ? $"no answer after wake ({_wakeReason})" : "not responding").ConfigureAwait(false); }
                }
            }
            else if (_rxBadSince != default) { _log($"receivers answer again after {(now - _rxBadSince).TotalSeconds:0.#} s"); _rxBadSince = default; _rxBackoff = TimeSpan.FromSeconds(20); }
            if (_wakeCheckAt != default && now >= _wakeCheckAt + WakeSettle) { _wakeCheckAt = default; _wakeReason = null; }

            // 2b. suspicion check: sound is entering the pipeline, nothing leaves it (a TIMELINE the receiver discards, a dead UDP path, a stuck link)
            {
                long pk = 0; bool anyUp = false;
                foreach (var s in (_group ?? grp).GetStatus()) { pk += s.Stats.PacketsSent; anyUp |= s.State == LinkState.Connected && s.Stats.Connected; }
                long snd = Interlocked.Read(ref _soundPumped);
                // With no link up nothing can leave: the links' own reconnect handles that and must not be torn down.
                if (pk != _lastPk || !anyUp) { _lastPk = pk; _lastSnd = snd; _stuckSince = default; }
                else if (snd - _lastSnd >= 100)
                {
                    if (_stuckSince == default) _stuckSince = now;
                    else if (now - _stuckSince >= SendStallAfter && now >= _nextRxRebuild)
                    {
                        _nextRxRebuild = now + _rxBackoff; _stuckSince = default;
                        _log($"sound frames keep arriving ({snd - _lastSnd} since the last packet left) but no packet was sent for {SendStallAfter.TotalSeconds:0} s; reconnecting the receivers");
                        foreach (var key in _members.Keys.ToList()) { Interlocked.Increment(ref _sendStallRebuilds); await ReconnectMemberAsync(key, "no packets leaving").ConfigureAwait(false); }
                        _lastPk = -1;
                    }
                }
            }


            // 3. verdict
            if (_group == null) { SetHealth(EngineHealth.Idle); return; }
            if (capProblem != null && now - _capBadSince >= CaptureLostAfter) SetHealth(new EngineHealth(EngineState.CaptureLost, capProblem, Array.Empty<string>()));
            else if (silent.Count > 0) SetHealth(new EngineHealth(EngineState.ReceiverNotResponding, null, silent));
            else if (Environment.TickCount64 - Volatile.Read(ref _pausedTick) < 1500) SetHealth(new EngineHealth(EngineState.Paused, null, Array.Empty<string>()));
            else SetHealth(new EngineHealth(EngineState.Streaming, null, Array.Empty<string>()));
        }
        catch (Exception ex) { _log("supervisor: " + ex.Message); }
        finally { _superviseGate.Release(); }
    }

    /// <summary>Throws the capture source away and starts a new one (fresh device enumerator, endpoint re-resolved).</summary>
    private async Task RebuildSourceAsync(IAudioSource src, string reason)
    {
        if (!await _lock.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false)) { _log("capture rebuild skipped: service busy"); return; }
        try
        {
            if (_disposed || !ReferenceEquals(src, _source)) return;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            await StopSourceAsync().ConfigureAwait(false);
            if (_group != null) StartSource();
            _log($"capture rebuilt ({reason}) in {sw.ElapsedMilliseconds} ms");
        }
        catch (Exception ex) { _log($"capture rebuild failed ({reason}): {ex.Message}"); }
        finally { _lock.Release(); }
    }

    /// <summary>The group exists but has no capture (creating it failed): try again with backoff.</summary>
    private async Task RestoreSourceAsync(DateTime now)
    {
        if (!await _lock.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false)) return;
        try
        {
            if (_disposed || _group == null || _source != null) return;
            SetHealth(new EngineHealth(EngineState.CaptureLost, "the audio capture could not be started", Array.Empty<string>()));
            if (now < _nextCapRebuild) return;
            _nextCapRebuild = now + _capBackoff;
            _capBackoff = TimeSpan.FromTicks(Math.Min(_capBackoff.Ticks * 2, TimeSpan.FromSeconds(60).Ticks));
            Interlocked.Increment(ref _captureRebuilds);
            try { StartSource(); _capBackoff = TimeSpan.FromSeconds(15); _nextCapRebuild = default; }
            catch (Exception ex) { _log("capture start failed (will retry): " + ex.Message); }
        }
        finally { _lock.Release(); }
    }

    /// <summary>Drops one receiver's session and sets it up again (the others keep playing).</summary>
    private async Task ReconnectMemberAsync(string key, string reason)
    {
        if (!await _lock.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false)) return;
        try
        {
            if (_disposed || _group == null || !_members.TryGetValue(key, out var m)) return;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            _log($"receiver {m.Device.Name}: {reason}; reconnecting it");
            try { await _group.RemoveDeviceAsync(key).ConfigureAwait(false); } catch (Exception ex) { _log("remove failed: " + ex.Message); }
            try
            {
                var st = await _group.AddDeviceAsync(m.Device, m.Volume, m.OffsetMs).ConfigureAwait(false);
                _members[st.Key] = m;
                _log($"receiver {m.Device.Name}: reconnected in {sw.ElapsedMilliseconds} ms");
            }
            catch (Exception ex)
            {
                _log($"receiver {m.Device.Name}: reconnect failed, will retry ({ex.Message})"); // the member stays: see the supervisor
            }
        }
        finally { _lock.Release(); }
    }

    /// <summary>One line for the periodic health log: pacing jitter of the send loop, retransmits, reconnects. Resets the jitter window.</summary>
    public string? HealthSummary()
    {
        var g = _group;
        if (g == null) return "engine idle";
        var st = g.GetStatus();
        long pk = 0, rtx = 0, miss = 0, rec = 0, down = 0;
        foreach (var s in st) { pk += s.Stats.PacketsSent; rtx += s.Stats.RetransmitsSent; miss += s.Stats.RetransmitMisses; rec += s.Stats.Reconnects; down += s.Stats.DroppedWhileDown; }
        double fbAge = -1, tmAge = -1; long tmGap = 0;
        foreach (var s in st) { fbAge = Math.Max(fbAge, s.Stats.FeedbackAgeMs); tmAge = Math.Max(tmAge, s.Stats.TimingAgeMs); tmGap = Math.Max(tmGap, s.Stats.MaxTimingGapMs); }
        var sh = _source?.Health ?? AudioSourceHealth.Unknown;
        double cbGap = _source?.TakeMaxCallbackGapMs() ?? 0;
        string lastEv = _lastSystemEvent == null ? "none" : $"\"{_lastSystemEvent}\" {(Clock() - _lastSystemEventAt).TotalMinutes:0.#} min ago";
        var si = g.SendInterval; var sc = g.SendCost;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        string text = string.Create(inv, $"engine: {st.Count} rx, frames {g.FramesSent}, send gap p99 {si.PercentileMs(99):0.0} max {si.MaxMs:0} ms, >20ms {si.CountAbove(20)}, >50ms {si.CountAbove(50)}, send cost max {sc.MaxMs:0.0} ms, packets {pk}, rtx {rtx} miss {miss}, reconnects {rec}, dropped-while-down {down}, send-errors {g.SendErrors}, capture-dropped {_source?.DroppedFrames ?? 0}, lead {g.Timeline.LeadMs:0} ms (max {g.Timeline.TakeMaxLeadMs():0}), ahead-skipped {g.Timeline.AheadSkipped}, skipped gaps {g.Timeline.GapsSkipped}, capture queue {_source?.QueuedFrames ?? 0}, backlog-dropped {BacklogDropped}, resyncs {LeadResyncs}, watchdog {WatchdogRestarts}, backlog dropped: sound {SoundBacklogDropped} silent {SilentBacklogDropped}, re-anchors {Interlocked.Read(ref _snaps)}, gate-skipped {Interlocked.Read(ref _gateSkipped)}, send-stall rebuilds {SendStallRebuilds} || state {_health.State}, capture: callback age {sh.CallbackAgeMs:0} ms, callback gap max {cbGap:0} ms, captured peak {sh.CapturedPeak:0.###} vs endpoint meter {sh.EndpointPeak:0.###}, deaf restarts {sh.DeafRestarts}, late callbacks {sh.LateCallbacks}, device restarts {sh.Restarts}{(sh.LastRestartReason == null ? "" : $" (last: {sh.LastRestartReason})")}, source rebuilds {CaptureRebuilds}, wake rebuilds {WakeRebuilds}, supervisor gaps {Interlocked.Read(ref _jumps)}; receivers: feedback age {fbAge:0} ms, timing age {tmAge:0} ms, timing gap max {tmGap} ms, rebuilds {ReceiverRebuilds}; last system event {lastEv}");
        si.Reset(); sc.Reset(); // per-window numbers: a glitch shows up in the line of its own interval
        return text;
    }

    private void ReportPumpError(Exception ex)
    {
        // Keep going: a transient failure in the source must not leave the receivers silently starved.
        _log("audio pump error (retrying): " + ex.Message); AudioStatus?.Invoke("Audio capture problem: " + ex.Message);
    }

    /// <summary>Thread-pool pump (used when <see cref="PumpTuning.DedicatedThread"/> is off).</summary>
    private async Task PumpAsync(IAudioSource src, StreamGroup group, CancellationToken ct)
    {
        var st = new PumpState();
        _level = 0;
        while (!ct.IsCancellationRequested)
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var frame = await src.ReadAsync(ct).ConfigureAwait(false);
                HandleFrame(st, frame, group);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ReportPumpError(ex);
            try { await Task.Delay(1000, ct).ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
    }

    /// <summary>
    /// Dedicated-thread pump: the thread is registered with MMCSS ("Pro Audio", priority AboveNormal) and the system timer runs at 1 ms
    /// while it lives, so wake-ups of the (timer-paced) source are not quantised to ~15.6 ms and the thread is not preempted by normal work.
    /// </summary>
    private Task StartDedicatedPump(IAudioSource src, StreamGroup group, CancellationToken ct)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var t = new Thread(() =>
        {
            var st = new PumpState();
            _level = 0;
            if (_tuning.HighResTimer) PlatformTuning.DisablePowerThrottling();
            using var timer = _tuning.HighResTimer ? PlatformTuning.BeginTimerResolution(1) : null;
            using var mm = _tuning.Mmcss ? PlatformTuning.EnterMmcss("Pro Audio") : null;
            using var gc = _tuning.SustainedLowLatencyGc ? PlatformTuning.SustainedLowLatencyGc() : null;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        while (!ct.IsCancellationRequested)
                        {
                            if (!src.TryRead(out var frame)) frame = src.ReadAsync(ct).AsTask().GetAwaiter().GetResult();
                            HandleFrame(st, frame, group);
                        }
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex)
                    {
                        ReportPumpError(ex);
                        try { Task.Delay(1000, ct).GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
                    }
                }
            }
            finally { done.TrySetResult(); }
        }) { IsBackground = true, Name = "Kolonka audio pump" };
        t.Start();
        return done.Task;
    }

    public async ValueTask DisposeAsync()
    {
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            _disposed = true;
            await StopAllAsync().ConfigureAwait(false); // TEARDOWN every receiver, then release the capture device
            _members.Clear();
        }
        finally { _lock.Release(); }
    }
}
