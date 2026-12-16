using Kolonka.Core.Discovery;

namespace Kolonka.Core.Streaming;

public enum LinkState { Connecting, Connected, Reconnecting, Disabled }

/// <summary>Cumulative per-receiver counters (they survive reconnects).</summary>
public sealed record ReceiverStats
{
    public bool Connected { get; init; }
    public int Reconnects { get; init; }
    public long DroppedWhileDown { get; init; }
    public long PacketsSent { get; init; }
    public long RetransmitRequests { get; init; }
    public long RetransmitsSent { get; init; }
    public long TimingRequests { get; init; }
    public long FeedbackOk { get; init; }
    /// <summary>Sum of the packet counts in all retransmit requests (>= RetransmitRequests).</summary>
    public long RetransmitPacketsRequested { get; init; }
    /// <summary>Requested packets no longer in the 1024-packet backlog (could not be resent).</summary>
    public long RetransmitMisses { get; init; }
    /// <summary>Messages the receiver sent on the event channel.</summary>
    public long EventMessages { get; init; }
    public long SyncSent { get; init; }
    /// <summary>Milliseconds since the receiver last answered a feedback poll / sent a timing request in the CURRENT session (-1 = unknown, e.g. between sessions).</summary>
    public double FeedbackAgeMs { get; init; } = -1;
    public double TimingAgeMs { get; init; } = -1;
    public long MaxTimingGapMs { get; init; }
}

/// <summary>One receiver connection as seen by <see cref="StreamGroup"/>. <see cref="ResilientStreamer"/> is the real implementation.</summary>
public interface IReceiverLink : IAsyncDisposable
{
    bool IsConnected { get; }
    /// <summary>Sends one encoded frame with the group's RTP timestamp. Must not throw for a receiver that is down (drop and count instead).</summary>
    void SendFrame(ReadOnlySpan<byte> encoded, uint rtpTimestamp);
    Task SetVolumeAsync(double linear, CancellationToken ct = default);
    /// <summary>Playout offset in seconds (positive = later), applied through the sync packets.</summary>
    double LatencyOffsetSeconds { get; set; }
    ReceiverStats GetStats();
    /// <summary>The receiver was re-discovered with a different address/TXT: use it for the next (re)connect. Default: ignore.</summary>
    void UpdateDevice(AirPlayDevice device) { }
    event Action<LinkState, string>? LinkStateChanged;
}

/// <summary>Creates a connected link. <paramref name="options"/> carries the group's shared timeline, latency, initial volume and offset.</summary>
public delegate Task<IReceiverLink> ReceiverLinkFactory(AirPlayDevice device, StreamerOptions options, Action<string>? log, CancellationToken ct);

/// <summary>Immutable snapshot of one receiver for UIs.</summary>
public sealed record ReceiverStatus(string Key, string Name, LinkState State, bool Enabled, double Volume, double LatencyOffsetMs, string? LastMessage, ReceiverStats Stats);

public sealed class StreamGroupOptions
{
    /// <summary>Base playout delay for every receiver (seconds); per-device offsets are added to it. Must be at least <see cref="MinLatencySeconds"/>; a negative per-device offset can never push the effective delay below 5 ms.</summary>
    public double LatencySeconds { get; set; } = 2.0;
    public int SampleRate { get; set; } = 44100;
    public int SamplesPerFrame { get; set; } = 352;
    /// <summary>Largest |per-device offset| in milliseconds; larger values are clamped.</summary>
    public double MaxOffsetMs { get; set; } = 500;
    public bool UseEventChannel { get; set; } = true;
    /// <summary>Replace for tests (fake receivers) or custom transports.</summary>
    public ReceiverLinkFactory? LinkFactory { get; set; }
    /// <summary>Replace for tests.</summary>
    public SharedTimeline? Timeline { get; set; }
}

/// <summary>
/// Multi-room sender: encode once, send the same frames (same RTP timestamps, one <see cref="SharedTimeline"/>) to N receivers, each with its
/// own session, encryption key, volume and latency offset. Receivers can be added, removed, enabled and disabled while audio is flowing, and one
/// receiver dropping or reconnecting never blocks or disturbs the others (every receiver has its own <see cref="ResilientStreamer"/>-style link;
/// <see cref="SendFrame"/> isolates exceptions per receiver).
/// </summary>
public sealed class StreamGroup : IAsyncDisposable
{
    sealed class Member
    {
        public required string Key, Name;
        public required AirPlayDevice Device { get => _dev; set => _dev = value; }
        volatile AirPlayDevice _dev = null!;
        public readonly SemaphoreSlim Op = new(1, 1);
        public volatile IReceiverLink? Link;
        public volatile bool Enabled = true, Removed;
        public volatile LinkState State = LinkState.Connecting;
        public double Volume = 1, OffsetMs;
        public string? Message;
        public ReceiverStats LastStats = new();
    }

    readonly StreamGroupOptions _opt;
    readonly Action<string>? _log;
    readonly ReceiverLinkFactory _factory;
    readonly object _gate = new();
    volatile Member[] _members = Array.Empty<Member>();
    double _master = 1;
    int _disposed;

    /// <summary>Lowest accepted base playout delay (seconds). What the receiver tolerates is a separate question: see docs/LATENCY.md.</summary>
    public const double MinLatencySeconds = 0.005;
    public SharedTimeline Timeline { get; }
    public double MasterVolume => Volatile.Read(ref _master);
    /// <summary>Raised (on a background thread) whenever a receiver's state, volume, offset or enabled flag changes. The string says why.</summary>
    public event Action<ReceiverStatus, string>? ReceiverChanged;
    /// <summary>Frames in which at least one receiver threw instead of dropping quietly (should stay 0).</summary>
    public long SendErrors => Interlocked.Read(ref _sendErrors);
    long _sendErrors;
    public long FramesSent => Interlocked.Read(ref _frames);
    long _frames;

    public StreamGroup(StreamGroupOptions? options = null, Action<string>? log = null)
    {
        _opt = options ?? new StreamGroupOptions();
        if (_opt.LatencySeconds < MinLatencySeconds) throw new ArgumentOutOfRangeException(nameof(options), $"LatencySeconds must be >= {MinLatencySeconds}.");
        _log = log;
        Timeline = _opt.Timeline ?? new SharedTimeline(_opt.SampleRate, _opt.SamplesPerFrame);
        _factory = _opt.LinkFactory ?? DefaultFactory;
    }

    static async Task<IReceiverLink> DefaultFactory(AirPlayDevice d, StreamerOptions o, Action<string>? log, CancellationToken ct)
        => await ResilientStreamer.StartAsync(d, o, log, ct).ConfigureAwait(false);

    public static string KeyOf(AirPlayDevice d) => d.DeviceId ?? d.Name;

    StreamerOptions OptionsFor(Member m) => new()
    {
        LatencySeconds = _opt.LatencySeconds, SampleRate = _opt.SampleRate, SamplesPerFrame = _opt.SamplesPerFrame,
        UseEventChannel = _opt.UseEventChannel, Timeline = Timeline,
        Volume = Effective(m.Volume), LatencyOffsetSeconds = ClampOffsetMs(m.OffsetMs) / 1000.0,
    };

    double Effective(double deviceVolume) => Math.Clamp(deviceVolume, 0, 1) * Math.Clamp(MasterVolume, 0, 1);
    double ClampOffsetMs(double ms) => Math.Clamp(ms, -_opt.MaxOffsetMs, _opt.MaxOffsetMs);

    // ---- membership ----

    /// <summary>
    /// Connects a receiver and starts feeding it. Safe while audio is flowing: the new receiver FLUSHes to the shared timeline's current
    /// position and the others are untouched. Throws (and does not add the device) if the first connection fails.
    /// </summary>
    public async Task<ReceiverStatus> AddDeviceAsync(AirPlayDevice device, double volume = 1.0, double latencyOffsetMs = 0, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var m = new Member { Key = KeyOf(device), Name = device.Name, Device = device, Volume = Math.Clamp(volume, 0, 1), OffsetMs = ClampOffsetMs(latencyOffsetMs) };
        lock (_gate)
        {
            if (_members.Any(x => x.Key == m.Key)) throw new InvalidOperationException("Device already in the group.");
            _members = _members.Append(m).ToArray();
        }
        bool entered = false;
        try
        {
            await m.Op.WaitAsync(ct).ConfigureAwait(false);
            entered = true;
            Notify(m, "adding");
            await ConnectAsync(m, ct).ConfigureAwait(false);
        }
        catch
        {
            // Also covers cancellation while waiting for the member's lock: the half-added member must not stay behind.
            lock (_gate) _members = _members.Where(x => x != m).ToArray();
            m.Removed = true;
            throw;
        }
        finally { if (entered) m.Op.Release(); }
        return Snapshot(m);
    }

    async Task ConnectAsync(Member m, CancellationToken ct)
    {
        m.State = LinkState.Connecting; m.Enabled = true;
        var link = await _factory(m.Device, OptionsFor(m), _log, ct).ConfigureAwait(false);
        link.LinkStateChanged += (s, msg) =>
        {
            if (m.Removed || !m.Enabled || (m.Link != null && m.Link != link)) return;
            m.State = s; m.Message = msg; Notify(m, msg);
        };
        if (m.Removed) { await link.DisposeAsync().ConfigureAwait(false); return; }
        m.Link = link;
        m.State = LinkState.Connected; m.Message = null;
        Notify(m, "connected");
    }

    public async Task RemoveDeviceAsync(string key)
    {
        Member? m;
        lock (_gate)
        {
            m = _members.FirstOrDefault(x => x.Key == key);
            if (m == null) return;
            _members = _members.Where(x => x != m).ToArray();
        }
        m.Removed = true;
        await m.Op.WaitAsync().ConfigureAwait(false);
        try { await DropLinkAsync(m).ConfigureAwait(false); }
        finally { m.Op.Release(); }
        m.State = LinkState.Disabled; m.Enabled = false;
        Notify(m, "removed");
    }

    async Task DropLinkAsync(Member m)
    {
        var l = m.Link; m.Link = null;
        if (l != null) { try { await l.DisposeAsync().ConfigureAwait(false); } catch (Exception ex) { _log?.Invoke("dispose: " + ex.Message); } }
    }

    /// <summary>
    /// Disables (TEARDOWN, receiver goes quiet, no more packets) or re-enables (full reconnect onto the running timeline) one receiver
    /// without interrupting the others. Settings (volume, offset) are kept while disabled. If re-enabling fails the receiver stays disabled and the exception propagates.
    /// </summary>
    public async Task SetEnabledAsync(string key, bool enabled, CancellationToken ct = default)
    {
        var m = Find(key);
        await m.Op.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (enabled == (m.Link != null)) { m.Enabled = enabled; return; }
            if (!enabled)
            {
                m.Enabled = false;
                await DropLinkAsync(m).ConfigureAwait(false);
                m.State = LinkState.Disabled; m.Message = null;
                Notify(m, "disabled");
            }
            else
            {
                try { await ConnectAsync(m, ct).ConfigureAwait(false); }
                catch (Exception ex) { m.Enabled = false; m.State = LinkState.Disabled; m.Message = "enable failed: " + ex.Message; Notify(m, m.Message); throw; }
            }
        }
        finally { m.Op.Release(); }
    }

    // ---- volume / latency ----

    /// <summary>Per-device volume 0..1 (multiplied by the master volume).</summary>
    public async Task SetVolumeAsync(string key, double volume, CancellationToken ct = default)
    {
        var m = Find(key);
        m.Volume = Math.Clamp(volume, 0, 1);
        await ApplyVolumeAsync(m, ct).ConfigureAwait(false);
        Notify(m, "volume");
    }

    /// <summary>Group master volume 0..1, multiplied into every device's volume.</summary>
    public async Task SetMasterVolumeAsync(double volume, CancellationToken ct = default)
    {
        Volatile.Write(ref _master, Math.Clamp(volume, 0, 1));
        foreach (var m in _members) { await ApplyVolumeAsync(m, ct).ConfigureAwait(false); Notify(m, "master volume"); }
    }

    async Task ApplyVolumeAsync(Member m, CancellationToken ct)
    {
        var l = m.Link;
        if (l == null) return;
        try { await l.SetVolumeAsync(Effective(m.Volume), ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _log?.Invoke($"volume on {m.Name}: {ex.Message}"); m.Message = "volume failed: " + ex.Message; }
    }

    /// <summary>The receiver was rediscovered (new address or TXT): later (re)connects of this member use the new data. No-op for unknown keys.</summary>
    public void UpdateDevice(AirPlayDevice device)
    {
        var m = _members.FirstOrDefault(x => x.Key == KeyOf(device));
        if (m == null) return;
        m.Device = device;
        m.Link?.UpdateDevice(device);
    }

    /// <summary>Per-device playout offset in ms (positive = this receiver plays later), clamped to +-MaxOffsetMs. Takes effect with the next sync packet (&lt;= 1 s).</summary>
    public void SetLatencyOffsetMs(string key, double ms)
    {
        var m = Find(key);
        m.OffsetMs = ClampOffsetMs(ms);
        var l = m.Link;
        if (l != null) l.LatencyOffsetSeconds = m.OffsetMs / 1000.0;
        Notify(m, "latency offset");
    }

    // ---- audio ----

    /// <summary>
    /// Sends one encoded frame to every enabled receiver with the same RTP timestamp. Call at real-time pace from one thread. Never throws
    /// because of a receiver; a failing one is skipped (and counted) so the others keep their timing.
    /// </summary>
    public void SendFrame(ReadOnlySpan<byte> encoded) => SendFrame(encoded, silent: false);

    /// <summary>Same, telling the timeline whether the frame is digital silence (a silent frame may be dropped to remove accumulated lead, see <see cref="SharedTimeline.TryNextFrame"/>).</summary>
    public void SendFrame(ReadOnlySpan<byte> encoded, bool silent)
    {
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_lastSendTs != 0) SendInterval.Record(t0 - _lastSendTs);
        _lastSendTs = t0;
        if (!Timeline.TryNextFrame(silent, out uint ts)) return;
        Interlocked.Increment(ref _frames);
        foreach (var m in _members)
        {
            var l = m.Link;
            if (l == null) continue;
            try { l.SendFrame(encoded, ts); }
            catch (Exception ex) { Interlocked.Increment(ref _sendErrors); _log?.Invoke($"send to {m.Name}: {ex.Message}"); }
        }
        SendCost.Record(System.Diagnostics.Stopwatch.GetTimestamp() - t0);
    }

    long _lastSendTs;
    /// <summary>Time between consecutive <see cref="SendFrame"/> calls (the producer's pacing jitter; ideal 7.98 ms).</summary>
    public IntervalHistogram SendInterval { get; } = new();
    /// <summary>Time one <see cref="SendFrame"/> call takes (claim timestamp + encrypt + UDP send for every receiver).</summary>
    public IntervalHistogram SendCost { get; } = new();

    /// <summary>Diagnostics/tests: the live link of a receiver (null while disabled).</summary>
    public IReceiverLink? GetLink(string key) => Find(key).Link;

    // ---- status ----

    Member Find(string key) => _members.FirstOrDefault(x => x.Key == key) ?? throw new KeyNotFoundException($"No such device in the group: {key}");

    ReceiverStatus Snapshot(Member m)
    {
        var l = m.Link;
        if (l != null) m.LastStats = l.GetStats();
        return new ReceiverStatus(m.Key, m.Name, m.State, m.Enabled, m.Volume, m.OffsetMs, m.Message, m.LastStats);
    }

    public IReadOnlyList<ReceiverStatus> GetStatus() => _members.Select(Snapshot).ToList();
    public ReceiverStatus GetStatus(string key) => Snapshot(Find(key));

    void Notify(Member m, string why)
    {
        var h = ReceiverChanged;
        if (h == null) return;
        try { h(Snapshot(m), why); } catch (Exception ex) { _log?.Invoke("ReceiverChanged handler: " + ex.Message); }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Member[] all;
        lock (_gate) { all = _members; _members = Array.Empty<Member>(); }
        await Task.WhenAll(all.Select(async m => { m.Removed = true; await m.Op.WaitAsync().ConfigureAwait(false); await DropLinkAsync(m).ConfigureAwait(false); })).ConfigureAwait(false);
    }
}
