using Kolonka.Core.Discovery;

namespace Kolonka.Core.Streaming;

/// <summary>
/// Wraps <see cref="AirPlay2Streamer"/> and re-establishes the whole session (pairing, SETUP, RECORD) with exponential backoff
/// when the control connection drops or the receiver stops answering. Frames sent while disconnected are dropped.
/// Counters are cumulative across reconnects. Implements <see cref="IReceiverLink"/> so a <see cref="StreamGroup"/> can drive it.
/// </summary>
public sealed class ResilientStreamer : IReceiverLink
{
    volatile AirPlayDevice _device;
    readonly StreamerOptions _opt;
    readonly Action<string>? _log;
    readonly CancellationTokenSource _cts = new();
    readonly Task _supervisor;
    readonly SharedTimeline? _ownTimeline;
    volatile AirPlay2Streamer? _current;
    double? _volume;
    double _offset;
    long _carryPackets, _carryRtxReq, _carryRtxSent, _carryTiming, _carryFeedback, _carryRtxPkts, _carryRtxMiss, _carryEvents, _carrySync;
    long _dropped;
    int _reconnects;

    public int Reconnects => _reconnects;
    public long DroppedWhileDown => Interlocked.Read(ref _dropped);
    public bool IsConnected => _current is { Failure: null };
    public AirPlay2Streamer? Current => _current;
    public event Action<string>? StateChanged;
    public event Action<LinkState, string>? LinkStateChanged;

    ResilientStreamer(AirPlayDevice d, StreamerOptions o, Action<string>? log, SharedTimeline? ownTimeline)
    {
        _device = d; _opt = o; _log = log; _volume = o.Volume; _offset = o.LatencyOffsetSeconds; _ownTimeline = ownTimeline;
        _supervisor = Task.Run(Supervise);
    }

    /// <summary>Connects the first time synchronously (so configuration errors surface), then supervises in the background.</summary>
    public static async Task<ResilientStreamer> StartAsync(AirPlayDevice device, StreamerOptions? options = null, Action<string>? log = null, CancellationToken ct = default)
    {
        options = options?.Clone() ?? new StreamerOptions();
        SharedTimeline? own = null;
        if (options.Timeline == null) options.Timeline = own = new SharedTimeline(options.SampleRate, options.SamplesPerFrame);
        var first = await AirPlay2Streamer.StartAsync(device, options, log, ct).ConfigureAwait(false);
        var r = new ResilientStreamer(device, options, log, own);
        r._current = first;
        return r;
    }

    /// <summary>Sends a frame at the next position of this streamer's private timeline (only when it was not given a shared one).</summary>
    public void SendFrame(ReadOnlySpan<byte> encoded)
    {
        if (_ownTimeline == null) throw new InvalidOperationException("This streamer uses a shared timeline: use SendFrame(encoded, rtpTimestamp).");
        SendFrame(encoded, _ownTimeline.NextFrame());
    }

    public void SendFrame(ReadOnlySpan<byte> encoded, uint rtpTimestamp)
    {
        var c = _current;
        if (c == null || c.Failure != null) { Interlocked.Increment(ref _dropped); return; }
        try { c.SendFrame(encoded, rtpTimestamp); }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or ObjectDisposedException or InvalidOperationException)
        { Interlocked.Increment(ref _dropped); }
    }

    public async Task SetVolumeAsync(double linear, CancellationToken ct = default)
    {
        _volume = linear;
        var c = _current;
        if (c != null && c.Failure == null) await c.SetVolumeAsync(linear, ct).ConfigureAwait(false);
    }

    public double LatencyOffsetSeconds
    {
        get => Volatile.Read(ref _offset);
        set { Volatile.Write(ref _offset, value); var c = _current; if (c != null) c.LatencyOffsetSeconds = value; }
    }

    public void UpdateDevice(AirPlayDevice device) => _device = device;

    public ReceiverStats GetStats()
    {
        var c = _current;
        return new ReceiverStats
        {
            Connected = IsConnected,
            Reconnects = Reconnects,
            DroppedWhileDown = DroppedWhileDown,
            PacketsSent = _carryPackets + (c?.PacketsSent ?? 0),
            RetransmitRequests = _carryRtxReq + (c?.RetransmitRequests ?? 0),
            RetransmitsSent = _carryRtxSent + (c?.RetransmitsSent ?? 0),
            TimingRequests = _carryTiming + (c?.TimingRequests ?? 0),
            FeedbackOk = _carryFeedback + (c?.FeedbackOk ?? 0),
            RetransmitPacketsRequested = _carryRtxPkts + (c?.RetransmitPacketsRequested ?? 0),
            RetransmitMisses = _carryRtxMiss + (c?.RetransmitMisses ?? 0),
            EventMessages = _carryEvents + (c?.EventMessages ?? 0),
            SyncSent = _carrySync + (c?.SyncSent ?? 0),
            FeedbackAgeMs = c != null ? c.FeedbackAgeMs : -1,
            TimingAgeMs = c != null ? c.TimingAgeMs : -1,
            MaxTimingGapMs = c?.MaxTimingGapMs ?? 0,
        };
    }

    void Raise(LinkState s, string msg) { StateChanged?.Invoke(msg); LinkStateChanged?.Invoke(s, msg); }

    async Task Supervise()
    {
        var ct = _cts.Token;
        var policy = new ReconnectPolicy { Jitter = 0.2 };
        long upSince = Environment.TickCount64; // the first session was connected before the supervisor started
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var c = _current;
                if (c != null && c.Failure == null) { await Task.Delay(250, ct).ConfigureAwait(false); continue; }

                if (c != null)
                {
                    _carryPackets += c.PacketsSent; _carryRtxReq += c.RetransmitRequests; _carryRtxSent += c.RetransmitsSent;
                    _carryTiming += c.TimingRequests; _carryFeedback += c.FeedbackOk;
                    _carryRtxPkts += c.RetransmitPacketsRequested; _carryRtxMiss += c.RetransmitMisses; _carryEvents += c.EventMessages; _carrySync += c.SyncSent;
                    _current = null;
                    Raise(LinkState.Reconnecting, "disconnected: " + c.Failure);
                    try { await c.DisposeAsync().ConfigureAwait(false); } catch { }
                    // a link that was up for a while is retried at once; one that dropped soon after connecting backs off
                    var wait = policy.OnDropped(TimeSpan.FromMilliseconds(Environment.TickCount64 - upSince));
                    if (wait > TimeSpan.Zero)
                    {
                        _log?.Invoke($"link dropped soon after connecting; retry in {wait.TotalMilliseconds:0} ms");
                        await Task.Delay(wait, ct).ConfigureAwait(false);
                    }
                }
                try
                {
                    var o = _opt.Clone();
                    o.Volume = _volume; o.LatencyOffsetSeconds = LatencyOffsetSeconds;
                    var n = await AirPlay2Streamer.StartAsync(_device, o, _log, ct).ConfigureAwait(false);
                    // DisposeAsync may have given up waiting for us (5 s): never leave a live session behind a disposed streamer.
                    if (ct.IsCancellationRequested) { try { await n.DisposeAsync().ConfigureAwait(false); } catch { } return; }
                    _current = n; Interlocked.Increment(ref _reconnects);
                    upSince = Environment.TickCount64;
                    if (ct.IsCancellationRequested && Interlocked.CompareExchange(ref _current, null, n) == n)
                    { try { await n.DisposeAsync().ConfigureAwait(false); } catch { } return; }
                    n.LatencyOffsetSeconds = LatencyOffsetSeconds; // in case it changed while connecting
                    Raise(LinkState.Connected, "reconnected");
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    var wait = policy.OnAttemptFailed();
                    _log?.Invoke($"reconnect failed: {ex.Message}; retry in {wait.TotalMilliseconds:0} ms");
                    await Task.Delay(wait, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { await _supervisor.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }
        var c = Interlocked.Exchange(ref _current, null);
        if (c != null) await c.DisposeAsync().ConfigureAwait(false);
        _cts.Dispose();
    }
}
