using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Kolonka.Core.Discovery;
using Kolonka.Core.Net;
using Kolonka.Core.Pairing;
using Kolonka.Core.Protocol;

namespace Kolonka.Core.Streaming;

public sealed class StreamerOptions
{
    /// <summary>Receiver-side playout delay in seconds (applied through the sync packets).</summary>
    public double LatencySeconds { get; set; } = 2.0;
    /// <summary>Linear volume 0..1; mapped to -30..0 dB. Null = leave the receiver's volume alone.</summary>
    public double? Volume { get; set; }
    /// <summary>Audio format bit for SETUP (0x40000 = ALAC 44100/16/2, 0x800 = PCM 44100/16/2).</summary>
    public long AudioFormat { get; set; } = 0x40000;
    /// <summary>Compression type: 1 = PCM, 2 = ALAC.</summary>
    public int CompressionType { get; set; } = 2;
    public string TimingProtocol { get; set; } = "NTP";
    public int SamplesPerFrame { get; set; } = 352;
    public int SampleRate { get; set; } = 44100;
    /// <summary>Connect the event channel (TCP) returned by SETUP#1.</summary>
    public bool UseEventChannel { get; set; } = true;
    /// <summary>RTP timeline shared with other receivers (see <see cref="StreamGroup"/>). Null = the streamer owns a private one.</summary>
    public SharedTimeline? Timeline { get; set; }
    /// <summary>Per-device playout offset in seconds (positive = this receiver plays later); applied through the sync packets.</summary>
    public double LatencyOffsetSeconds { get; set; }

    public StreamerOptions Clone() => (StreamerOptions)MemberwiseClone();
}

/// <summary>
/// One AirPlay 2 realtime audio session to one receiver: pairing, SETUP (session + audio stream), event channel,
/// NTP-style timing responder, sync/retransmit on the control socket, encrypted RTP, feedback keep-alive, RECORD/FLUSH/TEARDOWN.
/// Feed it encoded frames at real-time pace with <see cref="SendFrame"/>.
/// </summary>
public sealed class AirPlay2Streamer : IAsyncDisposable
{
    const string BplistType = "application/x-apple-binary-plist";
    readonly AirPlay2Session _session;
    readonly StreamerOptions _opt;
    readonly Action<string>? _log;
    readonly CancellationTokenSource _cts = new();
    readonly List<Task> _tasks = new();
    readonly object _sendLock = new();

    UdpClient? _timing, _control, _audio;
    TcpClient? _eventTcp;
    IPEndPoint? _remoteControl, _remoteData;
    AudioPacketBuilder? _builder;
    byte[] _shk = Array.Empty<byte>();
    readonly uint _sessionId = BinaryPrimitives.ReadUInt32LittleEndian(RandomNumberGenerator.GetBytes(4));
    ushort _seq;
    readonly SharedTimeline _timeline;
    readonly bool _ownsTimeline;
    double _offsetSeconds;
    // Retransmit backlog: 1024 fixed slots (allocated on first use, then reused) so the send path does not allocate per packet.
    readonly byte[]?[] _backlog = new byte[1024][];
    readonly int[] _backlogLen = new int[1024];
    readonly ushort[] _backlogSeq = new ushort[1024];
    SocketAddress? _remoteDataAddr;
    volatile bool _first = true;
    bool _tornDown; int _dumpN;

    public long PacketsSent { get; private set; }
    public long SyncSent { get; private set; }
    public long TimingRequests { get; private set; }
    public long RetransmitRequests { get; private set; }
    public long RetransmitsSent { get; private set; }
    public long EventMessages { get; private set; }
    public long FeedbackOk { get; private set; }
    long _lastTimingTick = Environment.TickCount64, _lastFeedbackTick = Environment.TickCount64, _maxTimingGapMs;
    /// <summary>Milliseconds since the receiver last sent a timing request / answered a feedback poll (since the session started when it never did). A receiver that is silent on both while the TCP connection looks fine is gone.</summary>
    public double TimingAgeMs => Environment.TickCount64 - Interlocked.Read(ref _lastTimingTick);
    public double FeedbackAgeMs => Environment.TickCount64 - Interlocked.Read(ref _lastFeedbackTick);
    /// <summary>Longest gap between two timing requests of this session (ms): how often this receiver really asks.</summary>
    public long MaxTimingGapMs => Interlocked.Read(ref _maxTimingGapMs);
    /// <summary>Sum of packet counts over all retransmit requests, and how many of those packets were no longer in the backlog.</summary>
    public long RetransmitPacketsRequested { get; private set; }
    public long RetransmitMisses { get; private set; }
    /// <summary>Per-packet cost of building+encrypting+sending one RTP packet, and the delay between receiving a timing request and sending the reply.</summary>
    public IntervalHistogram PacketCost { get; } = new();
    public IntervalHistogram TimingReplyDelay { get; } = new();
    /// <summary>First lines of the first few event-channel messages and of the first feedback reply (diagnostics; no addresses).</summary>
    public System.Collections.Concurrent.ConcurrentQueue<string> Observed { get; } = new();
    void Observe(string s) { if (Observed.Count < 24) Observed.Enqueue(s); }
    /// <summary>Times the RTP timeline was moved forward because the caller stopped sending for a while.</summary>
    public long GapsSkipped => _timeline.GapsSkipped;
    public SharedTimeline Timeline => _timeline;
    /// <summary>Playout offset of this receiver in seconds (positive = later). Takes effect with the next sync packet (at most 1 s).</summary>
    public double LatencyOffsetSeconds { get => Volatile.Read(ref _offsetSeconds); set => Volatile.Write(ref _offsetSeconds, value); }
    /// <summary>Debug/test: abruptly closes the control connection to simulate a network drop.</summary>
    public void SimulateDrop() => _session.Connection.Dispose();
    /// <summary>Set when the receiver closes the control connection or feedback fails repeatedly.</summary>
    public string? Failure { get; private set; }
    public AirPlay2Session Session => _session;
    public Dictionary<string, object?> SetupResponse { get; private set; } = new();
    public Dictionary<string, object?> StreamResponse { get; private set; } = new();

    AirPlay2Streamer(AirPlay2Session s, StreamerOptions o, Action<string>? log)
    {
        _session = s; _opt = o; _log = log;
        _seq = BinaryPrimitives.ReadUInt16LittleEndian(RandomNumberGenerator.GetBytes(2));
        _ownsTimeline = o.Timeline == null;
        _timeline = o.Timeline ?? new SharedTimeline(o.SampleRate, o.SamplesPerFrame);
        _offsetSeconds = o.LatencyOffsetSeconds;
    }

    string RtspUri => $"rtsp://{_session.Connection.LocalEndPoint!.Address.MapToIPv4()}/{_sessionId}";
    public static double VolumeToDb(double linear) => linear <= 0 ? -144.0 : -30.0 + 30.0 * Math.Clamp(linear, 0, 1);

    public static async Task<AirPlay2Streamer> StartAsync(AirPlayDevice device, StreamerOptions? options = null, Action<string>? log = null, CancellationToken ct = default)
    {
        options ??= new StreamerOptions();
        var session = await AirPlay2Session.ConnectAsync(device, log, ct).ConfigureAwait(false);
        var s = new AirPlay2Streamer(session, options, log);
        try { await s.SetupAsync(ct).ConfigureAwait(false); }
        catch { await s.DisposeAsync().ConfigureAwait(false); throw; }
        return s;
    }

    /// <summary>
    /// Protocol-experiment knobs (environment variables KOLONKA_*). Compiled in Debug builds only: they can dump the SETUP plists (which contain the
    /// stream key) to disk and change the wire protocol, so a shipped Release build must not honour them.
    /// </summary>
    static string? Knob(string name)
    {
#if DEBUG
        return Environment.GetEnvironmentVariable(name);
#else
        return null;
#endif
    }

    static UdpClient BindUdp(IPAddress local)
    {
        var u = local.IsIPv4MappedToIPv6 || local.AddressFamily == AddressFamily.InterNetwork ? new UdpClient(0, AddressFamily.InterNetwork) : new UdpClient(0, AddressFamily.InterNetworkV6);
        try
        {
            // Windows reports an ICMP "port unreachable" (e.g. after the receiver dropped its end) as a ConnectionReset on the next receive, which
            // would kill the timing/control loops for good. SIO_UDP_CONNRESET = disable that behaviour.
            if (OperatingSystem.IsWindows()) u.Client.IOControl(unchecked((int)0x9800000C), new byte[] { 0 }, null);
        }
        catch { /* best effort */ }
        return u;
    }

    /// <summary>Only the receiver we paired with may talk to our timing/control sockets (otherwise any LAN host could use them as a reflector).</summary>
    IPAddress? _peer;
    bool FromReceiver(IPEndPoint ep) => _peer is { } p && Norm(ep.Address).Equals(p);
    static IPAddress Norm(IPAddress a) => a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a;

    const int MaxRetransmitsPerRequest = 64, MaxEventBufferBytes = 256 * 1024;

    async Task<Dictionary<string, object?>> Rpc(string method, string uri, object plist, CancellationToken ct)
    {
        var wire = Plist.Write(plist);
        if (Knob("KOLONKA_DUMP") is string dp) File.WriteAllBytes(Path.Combine(dp, $"{method}-{++_dumpN}.bplist"), wire);
        var r = await _session.Connection.SendAsync(method, uri, wire, BplistType, null, ct).ConfigureAwait(false);
        if (!r.IsOk) throw new RtspException($"{method} failed: {r.Status} {r.Reason} (body {r.Body.Length} bytes{(r.Body.Length > 0 ? ": " + Describe(r.Body) : "")})", r);
        if (r.Body.Length > 0)
        {
            try { return Plist.Parse(r.Body) as Dictionary<string, object?> ?? new(); } catch { }
        }
        return new();
    }

    static string Describe(byte[] body)
    {
        try { return Plist.Dump(Plist.Parse(body), 0).Replace("\n", " "); } catch { return $"{body.Length} bytes"; }
    }

#if DEBUG
    /// <summary>Debug experiment only: the larger sender-identity dictionary (placeholder values that mimic an iPhone).</summary>
    static void AddFullSessionIdentity(Dictionary<string, object?> d)
    {
        d["isMultiSelectAirPlay"] = true; d["groupContainsGroupLeader"] = false; d["macAddress"] = "AA:BB:CC:DD:EE:FF";
        d["model"] = "iPhone14,3"; d["name"] = "Kolonka"; d["osBuildVersion"] = "20F66"; d["osName"] = "iPhone OS"; d["osVersion"] = "16.5";
        d["senderSupportsRelay"] = false; d["sourceVersion"] = "690.7.1"; d["statsCollectionEnabled"] = false;
    }
#endif

    async Task SetupAsync(CancellationToken ct)
    {
        // The session dictionary below is the minimal one verified against the HomePod; deviceID is a fixed placeholder (we are not an Apple device).
        var conn = _session.Connection;
        var local = conn.LocalEndPoint!.Address;
        _peer = Norm(conn.RemoteEndPoint!.Address);
        _timing = BindUdp(local);
        _control = BindUdp(local);
        _audio = BindUdp(local);
        int timingPort = ((IPEndPoint)_timing.Client.LocalEndPoint!).Port;
        int controlPort = ((IPEndPoint)_control.Client.LocalEndPoint!).Port;
        _log?.Invoke($"local udp: timing {timingPort}, control {controlPort}");

        // --- SETUP 1: session / timing / event ---
        var setup1 = new Dictionary<string, object?>
        {
            ["deviceID"] = "AA:BB:CC:DD:EE:FF",
            ["sessionUUID"] = Guid.NewGuid().ToString().ToUpperInvariant(),
            ["timingPort"] = (long)timingPort,
            ["timingProtocol"] = _opt.TimingProtocol,
        };
#if DEBUG
        if (Knob("KOLONKA_FULL1") != null) AddFullSessionIdentity(setup1);
#endif
        _tasks.Add(Task.Run(() => TimingLoop(_cts.Token)));
        SetupResponse = await Rpc("SETUP", RtspUri, setup1, ct).ConfigureAwait(false);
        _log?.Invoke("SETUP#1 response keys: " + string.Join(",", SetupResponse.Keys));
        await Task.Delay(int.Parse(Knob("KOLONKA_DELAY") ?? "300"), ct).ConfigureAwait(false);
        _log?.Invoke($"timing requests so far: {TimingRequests}");
        int eventPort = Convert.ToInt32(SetupResponse.GetValueOrDefault("eventPort") ?? 0);
        if (eventPort != 0 && _opt.UseEventChannel) await ConnectEventsAsync(eventPort, ct).ConfigureAwait(false);

        // --- RECORD (the receiver wants it before the stream SETUP; SETUP#1 answered "skipRecord") ---
        if (Knob("KOLONKA_NORECORD") == null)
        {
            var rec = await conn.SendAsync("RECORD", RtspUri, ct: ct).ConfigureAwait(false);
            if (!rec.IsOk) throw new RtspException($"RECORD failed: {rec.Status} {rec.Reason}", rec);
            _log?.Invoke("RECORD ok");
        }

        // --- SETUP 2: realtime audio stream ---
        _shk = _session.Keys.SharedSecret.AsSpan(0, 32).ToArray(); // the receiver derives the same key from the pairing
        long latency = (long)(_opt.LatencySeconds * _opt.SampleRate);
        var stream = new Dictionary<string, object?>
        {
            ["audioFormat"] = _opt.AudioFormat,
            ["audioMode"] = "default",
            ["controlPort"] = (long)controlPort,
            ["ct"] = (long)_opt.CompressionType,
            ["isMedia"] = true,
            ["latencyMax"] = Math.Max(88200L, latency + _opt.SampleRate),
            ["latencyMin"] = Math.Max(1L, Math.Min(11025L, latency)), // was a fixed 0.25 s: must not exceed the requested delay
            ["shk"] = _shk,
            ["spf"] = (long)_opt.SamplesPerFrame,
            ["sr"] = (long)_opt.SampleRate,
            ["type"] = 0x60L,
            ["supportsDynamicStreamID"] = false,
            ["streamConnectionID"] = (long)_sessionId,
        };
        // Debug knobs for live protocol experiments: KOLONKA_OMIT=key,key  KOLONKA_SETINT=key=val  KOLONKA_SETSTR=key=val
        foreach (var k in (Knob("KOLONKA_OMIT") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)) stream.Remove(k);
        if (Knob("KOLONKA_SETINT") is string si) foreach (var kv in si.Split(',')) { var p = kv.Split('='); stream[p[0]] = long.Parse(p[1]); }
        if (Knob("KOLONKA_SETSTR") is string ss) foreach (var kv in ss.Split(',')) { var p = kv.Split('='); stream[p[0]] = p[1]; }
        var setup2 = new Dictionary<string, object?> { ["streams"] = new List<object?> { stream } };
        var resp2 = await Rpc("SETUP", RtspUri, setup2, ct).ConfigureAwait(false);
        var streams = resp2.GetValueOrDefault("streams") as List<object?> ?? throw new RtspException("SETUP#2 reply has no streams");
        StreamResponse = streams[0] as Dictionary<string, object?> ?? throw new RtspException("SETUP#2 stream entry malformed");
        int dataPort = Convert.ToInt32(StreamResponse["dataPort"]);
        int remoteControlPort = Convert.ToInt32(StreamResponse["controlPort"]);
        var remoteAddr = conn.RemoteEndPoint!.Address.MapToIPv4();
        _remoteData = new IPEndPoint(remoteAddr, dataPort);
        _remoteDataAddr = _remoteData.Serialize();
        _remoteControl = new IPEndPoint(remoteAddr, remoteControlPort);
        _log?.Invoke($"SETUP#2 ok: stream reply {Plist.Dump(StreamResponse, 0).Replace("\n", " ")}; remote data/control ports {dataPort}/{remoteControlPort}");
        _builder = new AudioPacketBuilder(_shk, _sessionId);

        _tasks.Add(Task.Run(() => ControlLoop(_cts.Token)));

        // Taken as late as possible: a device joining a running group must FLUSH to where the shared timeline is now.
        var rtpInfo = $"seq={_seq};rtptime={_timeline.CurrentTs}";
        var flush = await conn.SendAsync("FLUSH", RtspUri, headers: new Dictionary<string, string> { ["RTP-Info"] = rtpInfo }, ct: ct).ConfigureAwait(false);
        _log?.Invoke($"FLUSH -> {flush.Status}");


        if (_opt.Volume is double v) await SetVolumeAsync(v, ct).ConfigureAwait(false);
        _tasks.Add(Task.Run(() => FeedbackLoop(_cts.Token)));
        _tasks.Add(Task.Run(() => SyncLoop(_cts.Token)));
    }

    public async Task SetVolumeAsync(double linear, CancellationToken ct = default)
    {
        var db = VolumeToDb(linear);
        var r = await _session.Connection.SendAsync("SET_PARAMETER", RtspUri,
            Encoding.ASCII.GetBytes($"volume: {db.ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture)}\r\n"), "text/parameters", ct: ct).ConfigureAwait(false);
        _log?.Invoke($"SET_PARAMETER volume {db:0.0} dB -> {r.Status}");
    }

    /// <summary>Sends one already-encoded 352-sample frame at the next position of the private timeline. Call at real-time pace.</summary>
    public void SendFrame(ReadOnlySpan<byte> encoded)
    {
        if (!_ownsTimeline) throw new InvalidOperationException("This streamer uses a shared timeline: use SendFrame(encoded, rtpTimestamp).");
        SendFrame(encoded, _timeline.NextFrame());
    }

    /// <summary>Sends one already-encoded frame with an RTP timestamp claimed from the (shared) timeline.</summary>
    public void SendFrame(ReadOnlySpan<byte> encoded, uint rtpTimestamp)
    {
        if (_builder == null || _audio == null || _remoteData == null) throw new InvalidOperationException("Not started");
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        lock (_sendLock)
        {
            int slot = _seq % 1024;
            var pkt = _backlog[slot] ??= new byte[AudioPacketBuilder.PacketSize(1500)];
            int len = _builder.Build(_seq, rtpTimestamp, encoded, _first, pkt);
            _first = false;
            _backlogLen[slot] = len; _backlogSeq[slot] = _seq;
#if DEBUG
            if (!TestImpairment(slot, len)) { _seq++; PacketsSent++; PacketCost.Record(System.Diagnostics.Stopwatch.GetTimestamp() - t0); return; }
#endif
            _audio.Client.SendTo(pkt.AsSpan(0, len), SocketFlags.None, _remoteDataAddr!);
            _seq++; PacketsSent++;
            PacketCost.Record(System.Diagnostics.Stopwatch.GetTimestamp() - t0);
        }
    }

#if DEBUG
    // ---- Debug-only network impairment for latency experiments (never compiled into Release) ----
    // KOLONKA_LOSS=<percent>        drop that share of outgoing audio packets (they stay in the retransmit backlog)
    // KOLONKA_STALL=<ms>@<period s>  every <period> seconds hold all packets for <ms> and then send them in one burst (a Wi-Fi stall)
    static readonly double ImpLoss = double.TryParse(Environment.GetEnvironmentVariable("KOLONKA_LOSS"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var l) ? l / 100.0 : 0;
    static readonly (double Ms, double PeriodS) ImpStall = ParseStall(Environment.GetEnvironmentVariable("KOLONKA_STALL"));
    static (double, double) ParseStall(string? s)
    {
        if (string.IsNullOrEmpty(s) || s.Split('@') is not [var a, var b]) return (0, 0);
        var c = System.Globalization.CultureInfo.InvariantCulture;
        return double.TryParse(a, System.Globalization.NumberStyles.Float, c, out var ms) && double.TryParse(b, System.Globalization.NumberStyles.Float, c, out var p) ? (ms, p) : (0, 0);
    }
    readonly Random _impRng = new(1234);
    readonly List<(int Slot, int Len)> _held = new();
    long _stallEnd, _nextStall;
    public long ImpairedDropped { get; private set; }
    public long ImpairedHeld { get; private set; }

    /// <summary>Returns true when the caller should send the packet normally; false when it was dropped or held (and, if a hold just ended, the held ones were flushed).</summary>
    bool TestImpairment(int slot, int len)
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (ImpStall.Ms > 0)
        {
            if (_nextStall == 0) _nextStall = now + (long)(ImpStall.PeriodS * System.Diagnostics.Stopwatch.Frequency);
            if (_stallEnd == 0 && now >= _nextStall) { _stallEnd = now + (long)(ImpStall.Ms * System.Diagnostics.Stopwatch.Frequency / 1000.0); }
            if (_stallEnd != 0)
            {
                if (now < _stallEnd) { _held.Add((slot, len)); ImpairedHeld++; return false; }
                foreach (var (s, n) in _held) _audio!.Client.SendTo(_backlog[s]!.AsSpan(0, n), SocketFlags.None, _remoteDataAddr!);
                _held.Clear(); _stallEnd = 0; _nextStall = now + (long)(ImpStall.PeriodS * System.Diagnostics.Stopwatch.Frequency);
            }
        }
        if (ImpLoss > 0 && _impRng.NextDouble() < ImpLoss) { ImpairedDropped++; return false; }
        return true;
    }
#endif

    // ---- background loops ----

    async Task TimingLoop(CancellationToken ct)
    {
        var u = _timing!;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var r = await u.ReceiveAsync(ct).ConfigureAwait(false);
                long rx = System.Diagnostics.Stopwatch.GetTimestamp();
                var now = Ntp.Now();
                if (!FromReceiver(r.RemoteEndPoint)) continue;
                if (!TimingPacket.TryDecode(r.Buffer, out var req) || req.Type != TimingPacket.TypeRequest)
                { _log?.Invoke($"timing: unexpected packet {r.Buffer.Length}b type {(r.Buffer.Length > 1 ? r.Buffer[1] : 0):X2}"); continue; }
                { long tn = Environment.TickCount64, tp = Interlocked.Exchange(ref _lastTimingTick, tn); if (TimingRequests > 0) { long g = tn - tp; if (g > Interlocked.Read(ref _maxTimingGapMs)) Interlocked.Exchange(ref _maxTimingGapMs, g); } }
                TimingRequests++; if (TimingRequests <= 3) _log?.Invoke($"timing request from receiver: type {req.Type:X2} seq {req.Seq} proto {req.Proto:X2}");
                var reply = TimingPacket.Reply(req, now).Encode();
                await u.SendAsync(reply, reply.Length, r.RemoteEndPoint).ConfigureAwait(false);
                TimingReplyDelay.Record(System.Diagnostics.Stopwatch.GetTimestamp() - rx);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex) { _log?.Invoke("timing loop: " + ex.Message); }
    }

    async Task ControlLoop(CancellationToken ct)
    {
        var u = _control!;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var r = await u.ReceiveAsync(ct).ConfigureAwait(false);
                if (!FromReceiver(r.RemoteEndPoint)) continue;
                if (ControlPackets.TryDecodeRetransmitRequest(r.Buffer, out var seq, out var count))
                {
                    RetransmitRequests++; RetransmitPacketsRequested += count;
                    if (RetransmitRequests <= 5) Observe($"retransmit request #{RetransmitRequests}: {count} packet(s)");
                    for (int i = 0; i < Math.Min((int)count, MaxRetransmitsPerRequest); i++)
                    {
                        ushort s = (ushort)(seq + i);
                        byte[]? p;
                        lock (_sendLock) p = _backlogSeq[s % 1024] == s && _backlog[s % 1024] is { } slot ? slot.AsSpan(0, _backlogLen[s % 1024]).ToArray() : null;
                        if (p != null)
                        {
                            var resp = ControlPackets.EncodeRetransmitResponse(p);
                            await u.SendAsync(resp, resp.Length, r.RemoteEndPoint).ConfigureAwait(false);
                            RetransmitsSent++;
                        }
                        else RetransmitMisses++;
                    }
                }
                else _log?.Invoke($"control: unhandled packet {r.Buffer.Length}b type {(r.Buffer.Length > 1 ? r.Buffer[1] : 0):X2}");
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex) { _log?.Invoke("control loop: " + ex.Message); }
    }

    async Task SyncLoop(CancellationToken ct)
    {
        try
        {
            bool first = true;
            while (!ct.IsCancellationRequested)
            {
                if (_first) { await Task.Delay(20, ct).ConfigureAwait(false); continue; }
                ulong now = Ntp.Now();
                if (!_timeline.TrySyncPoint(now, _opt.LatencySeconds, LatencyOffsetSeconds, out var audible, out var rtpNow))
                { await Task.Delay(20, ct).ConfigureAwait(false); continue; }
                var pkt = ControlPackets.EncodeSync(first, audible, now, rtpNow);
                await _control!.SendAsync(pkt, pkt.Length, _remoteControl!).ConfigureAwait(false);
                SyncSent++; first = false;
                await Task.Delay(1000, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex) { _log?.Invoke("sync loop: " + ex.Message); }
    }

    async Task FeedbackLoop(CancellationToken ct)
    {
        int fails = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(2000, ct).ConfigureAwait(false);
                try
                {
                    // A receiver that vanished without closing the TCP connection (power cut, Wi-Fi gone) would otherwise block here for the
                    // 15 s read timeout; give up on a single feedback after 6 s.
                    using var rc = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    rc.CancelAfter(TimeSpan.FromSeconds(6));
                    var r = await _session.Connection.SendAsync("POST", "/feedback", ct: rc.Token).ConfigureAwait(false);
                    if (r.IsOk)
                    {
                        FeedbackOk++; fails = 0; Interlocked.Exchange(ref _lastFeedbackTick, Environment.TickCount64);
                        if (FeedbackOk <= 2 && r.Body.Length > 0)
                        {
                            var dump = Plist.Dump(Plist.Parse(r.Body), 2).Replace("\n", " | ");
                            _log?.Invoke("feedback body: " + dump); Observe("feedback: " + dump);
                        }
                    }
                    else if (++fails >= 3) { Failure = $"feedback status {r.Status}"; }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    if (++fails >= 2) { Failure = "receiver not responding (feedback timed out)"; _log?.Invoke(Failure); return; }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { Failure = "control connection lost: " + ex.Message; _log?.Invoke(Failure); return; }
            }
        }
        catch (OperationCanceledException) { }
    }

    async Task ConnectEventsAsync(int port, CancellationToken ct)
    {
        // Receiver-initiated messages arrive here. Keys are derived from the pairing secret; direction labels are the
        // receiver's, so our write key uses the "Read" label.
        var wk = HapCrypto.Hkdf(_session.Keys.SharedSecret, "Events-Salt", "Events-Read-Encryption-Key");
        var rk = HapCrypto.Hkdf(_session.Keys.SharedSecret, "Events-Salt", "Events-Write-Encryption-Key");
        var addr = _session.Connection.RemoteEndPoint!.Address;
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                var tcp = new TcpClient { NoDelay = true };
                await tcp.ConnectAsync(addr, port, ct).ConfigureAwait(false);
                _eventTcp = tcp;
                break;
            }
            catch (SocketException) when (attempt < 4) { await Task.Delay(500, ct).ConfigureAwait(false); }
        }
        var stream = new HapEncryptedStream(_eventTcp!.GetStream(), wk, rk);
        _log?.Invoke("event channel connected");
        _tasks.Add(Task.Run(() => EventLoop(stream, _cts.Token)));
    }

    async Task EventLoop(Stream s, CancellationToken ct)
    {
        try
        {
            var buf = new List<byte>();
            var one = new byte[1024];
            while (!ct.IsCancellationRequested)
            {
                int n = await s.ReadAsync(one, ct).ConfigureAwait(false);
                if (n == 0) { _log?.Invoke("event channel closed by receiver"); return; }
                buf.AddRange(one.AsSpan(0, n).ToArray());
                if (buf.Count > MaxEventBufferBytes) { _log?.Invoke("event channel: message too large, closing"); return; }
                while (TryTakeMessage(buf, out var head, out var body))
                {
                    EventMessages++;
                    var lines = head.Split("\r\n");
                    _log?.Invoke($"event: {lines[0]} ({body.Length} body bytes)");
                    Observe($"event: {lines[0]} ({body.Length} body bytes)");
                    string cseq = lines.FirstOrDefault(l => l.StartsWith("CSeq:", StringComparison.OrdinalIgnoreCase))?.Split(':')[1].Trim() ?? "0";
                    if (!lines[0].StartsWith("RTSP/")) // a request: acknowledge
                    {
                        var reply = Encoding.ASCII.GetBytes($"RTSP/1.0 200 OK\r\nContent-Length: 0\r\nServer: AirTunes/366.0\r\nCSeq: {cseq}\r\n\r\n");
                        await s.WriteAsync(reply, ct).ConfigureAwait(false);
                        await s.FlushAsync(ct).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex) { _log?.Invoke("event loop: " + ex.Message); }
    }

    static bool TryTakeMessage(List<byte> buf, out string head, out byte[] body)
    {
        head = ""; body = Array.Empty<byte>();
        for (int i = 3; i < buf.Count; i++)
        {
            if (buf[i] == '\n' && buf[i - 1] == '\r' && buf[i - 2] == '\n' && buf[i - 3] == '\r')
            {
                head = Encoding.ASCII.GetString(buf.GetRange(0, i + 1).ToArray());
                int len = 0;
                foreach (var l in head.Split("\r\n"))
                    if (l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) int.TryParse(l.AsSpan(15).Trim(), out len);
                if (len < 0 || len > MaxEventBufferBytes) len = 0;
                if (buf.Count < i + 1 + len) return false;
                body = buf.GetRange(i + 1, len).ToArray();
                buf.RemoveRange(0, i + 1 + len);
                return true;
            }
        }
        return false;
    }

    public async Task StopAsync()
    {
        if (_tornDown) return;
        _tornDown = true;
        _cts.Cancel(); // stop feedback first so TEARDOWN does not race it on the RTSP lock
        try { await Task.WhenAll(_tasks).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        try
        {
            using var c = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            if (_builder != null)
                await _session.Connection.SendAsync("TEARDOWN", RtspUri, headers: new Dictionary<string, string> { ["Session"] = _sessionId.ToString() }, ct: c.Token).ConfigureAwait(false);
        }
        catch { }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _timing?.Dispose(); _control?.Dispose(); _audio?.Dispose(); _eventTcp?.Dispose();
        _builder?.Dispose();
        _session.Dispose();
        _cts.Dispose();
    }
}
