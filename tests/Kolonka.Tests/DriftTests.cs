using System.Collections.Concurrent;
using System.Net;
using Kolonka.Audio;
using Kolonka.AppCore.Services;
using Kolonka.Core.Discovery;
using Kolonka.Core.Streaming;

namespace Kolonka.Tests;

/// <summary>
/// "Sound is late after the app idled for a long time, only reconnecting fixes it." Root cause: the shared RTP timeline only corrected a producer
/// that fell BEHIND the wall clock. A producer that ends up AHEAD (clock-rate drift between capture clock and system clock over hours, a system
/// clock step, or a stalled sender that flushes its captured backlog in a burst after the 250 ms resync jump) keeps that lead forever, and the
/// receiver holds the audio that much longer. Deterministic simulation with a fake NTP clock.
/// </summary>
public class TimelineDriftTests
{
    private const double Frame = 352.0 / 44100.0; // 7.98 ms

    private sealed class Clock
    {
        public double T; // seconds since start
        private readonly ulong _base = Ntp.FromUnixTicks100ns(DateTime.UnixEpoch.AddYears(56).Ticks - DateTime.UnixEpoch.Ticks);
        public ulong Now() => Ntp.AddSeconds(_base, T);
    }

    private static (SharedTimeline tl, Clock clk) Make(uint startTs = 12345)
    {
        var c = new Clock();
        return (new SharedTimeline(44100, 352, c.Now, startTs), c);
    }

    private static void Run(SharedTimeline tl, Clock c, double seconds, bool silent)
    {
        for (double end = c.T + seconds; c.T < end; c.T += Frame) tl.TryNextFrame(silent, out _);
    }

    [Fact]
    public void Steady_stream_has_no_lead_and_never_drops_a_frame()
    {
        var (tl, c) = Make();
        Run(tl, c, 600, silent: false);
        Run(tl, c, 600, silent: true);
        Assert.InRange(tl.LeadMs, -15, 15);
        Assert.Equal(0, tl.AheadSkipped);
        Assert.Equal(0, tl.GapsSkipped);
    }

    [Fact]
    public void A_sender_stall_followed_by_a_backlog_burst_leaves_the_stream_ahead_by_the_stall_length_and_silence_heals_it()
    {
        var (tl, c) = Make();
        Run(tl, c, 10, silent: false);
        // 3 s stall: the capture kept producing, the sender did not. Then the whole backlog is sent at once.
        c.T += 3.0;
        for (int i = 0; i < (int)(3.0 / Frame); i++) tl.TryNextFrame(silent: false, out _);
        Assert.InRange(tl.LeadMs, 2500, 3100); // the "audio is 3 s late" state
        // Sound frames are never dropped, however far ahead.
        Assert.True(tl.TryNextFrame(false, out _));
        Assert.Equal(0, tl.AheadSkipped);
        // As soon as the stream is silent the lead is worked off, one frame period per dropped frame, and nothing audible is lost.
        Run(tl, c, 3.3, silent: true);
        Assert.InRange(tl.LeadMs, -15, 20);
        Assert.InRange(tl.AheadSkipped, 300, 400);
        // And it stays healed when sound resumes.
        Run(tl, c, 30, silent: false);
        Assert.InRange(tl.LeadMs, -15, 20);
    }

    [Fact]
    public void Clock_rate_drift_over_8_hours_of_silence_does_not_accumulate_delay()
    {
        var (tl, c) = Make();
        // The capture/silence clock runs 100 ppm fast relative to the system clock: its frame period is slightly shorter than the wall period.
        double period = Frame / 1.0001; double maxLead = 0;
        for (double end = 8 * 3600; c.T < end; c.T += period) { tl.TryNextFrame(true, out _); if (tl.LeadMs > maxLead) maxLead = tl.LeadMs; }
        Assert.True(maxLead < 60, $"lead peaked at {maxLead:0} ms");
        Assert.True(tl.AheadSkipped > 100, "the surplus must have been removed by dropping silent frames");
        // Playback starts after the long idle: the effective latency is still the configured one (lead ~ 0), not +2.9 s.
        Run(tl, c, 5, silent: false);
        Assert.InRange(tl.LeadMs, -50, 45);
    }

    [Fact]
    public void Without_silent_frames_to_drop_the_same_drift_adds_almost_three_seconds()
    {
        // Documents the failure mode the fix cannot remove by itself (sound only): the hard fallback in ReceiverService rebuilds the group then.
        var (tl, c) = Make();
        double period = Frame / 1.0001;
        for (double end = 8 * 3600; c.T < end; c.T += period) tl.TryNextFrame(false, out _);
        Assert.InRange(tl.LeadMs, 2500, 3300);
    }

    [Fact]
    public void Timestamps_wrap_around_32_bits_without_confusing_lead_or_resync()
    {
        var (tl, c) = Make(startTs: uint.MaxValue - 200_000);
        Run(tl, c, 3600, silent: true); // wraps the 32-bit RTP counter
        Assert.InRange(tl.LeadMs, -15, 15);
        c.T += 1.0; // a 1 s producer stall is still resynchronised forward (the existing behaviour)
        tl.TryNextFrame(false, out _);
        Assert.Equal(1, tl.GapsSkipped);
        Assert.InRange(tl.LeadMs, -20, 20);
    }

    [Fact]
    public void A_wall_clock_step_backwards_is_recovered_in_silence()
    {
        var (tl, c) = Make();
        Run(tl, c, 20, silent: true);
        c.T -= 2.0; // time sync steps the system clock back 2 s: the stream is now 2 s ahead of "now"
        tl.TryNextFrame(true, out _);
        Assert.InRange(tl.LeadMs, 1900, 2100);
        Run(tl, c, 2.5, silent: true);
        Assert.InRange(tl.LeadMs, -15, 20);
    }
}

[Collection("serial")]
public class PumpBacklogTests
{
    private sealed class BacklogSource : IAudioSource
    {
        private readonly ConcurrentQueue<AudioFrame> _q = new();
        public AudioSourceState State => AudioSourceState.Running;
        public AudioDeviceInfo? CurrentDevice => null;
        public event EventHandler? FramesAvailable { add { } remove { } }
        public event EventHandler<string>? StatusChanged { add { } remove { } }
        public long DroppedFrames => 0;
        public int QueuedFrames => _q.Count;
        public BacklogSource(int frames)
        {
            for (int i = 0; i < frames; i++)
            {
                var pcm = new byte[AudioFormat.FrameBytes];
                pcm[0] = 1; pcm[1] = 1;
                _q.Enqueue(new AudioFrame(pcm, (uint)(i * AudioFormat.FrameSamples), 10, false));
            }
        }
        public void Start(string? deviceId = null) { }
        public void Stop() { }
        public bool TryRead(out AudioFrame frame) => _q.TryDequeue(out frame!);
        public async ValueTask<AudioFrame> ReadAsync(CancellationToken ct = default)
        {
            while (!ct.IsCancellationRequested) { if (_q.TryDequeue(out var f)) return f; await Task.Delay(5, ct); }
            throw new OperationCanceledException(ct);
        }
        public void Dispose() { }
    }

    private sealed class CountLink : IReceiverLink
    {
        public int Frames;
        public double LatencyOffsetSeconds { get; set; }
        public bool IsConnected => true;
        public event Action<LinkState, string>? LinkStateChanged { add { } remove { } }
        public void SendFrame(ReadOnlySpan<byte> encoded, uint ts) => Interlocked.Increment(ref Frames);
        public Task SetVolumeAsync(double linear, CancellationToken ct = default) => Task.CompletedTask;
        public ReceiverStats GetStats() => new() { Connected = true, PacketsSent = Frames };
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static AirPlayDevice Dev() => AirPlayDevice.FromTxt("Room", "room.local", 7000, new[] { IPAddress.Parse("192.0.2.10") }, new Dictionary<string, string> { ["deviceid"] = "Room" });

    [Fact]
    public async Task A_stale_capture_backlog_is_dropped_instead_of_being_sent_late_as_a_burst()
    {
        var link = new CountLink(); var log = new List<string>();
        await using var svc = new ReceiverService(m => { lock (log) log.Add(m); }, _ => new BacklogSource(400), (d, o, l, ct) => Task.FromResult<IReceiverLink>(link));
        await svc.ConnectAsync(Dev(), 0.1, 0);
        await Task.Delay(400);
        Assert.True(svc.BacklogDropped >= 240, $"dropped {svc.BacklogDropped}");
        Assert.True(link.Frames <= 170, $"{link.Frames} frames went out; the stale backlog must not be sent");
        lock (log) Assert.Contains(log, l => l.Contains("fell behind"));
    }

    [Fact]
    public async Task A_persistent_lead_triggers_a_rebuild_of_the_group_as_the_last_resort()
    {
        int created = 0; var log = new List<string>();
        await using var svc = new ReceiverService(m => { lock (log) log.Add(m); }, _ => new ToneSource(),
            (d, o, l, ct) => { Interlocked.Increment(ref created); return Task.FromResult<IReceiverLink>(new CountLink()); })
        { WatchdogInterval = TimeSpan.FromMilliseconds(40), LeadResyncMs = -10_000, LeadResyncAfter = TimeSpan.FromMilliseconds(150) }; // any lead counts as "too much"
        await svc.ConnectAsync(Dev(), 0.1, 0);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (svc.LeadResyncs == 0 && sw.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(20);
        Assert.True(svc.LeadResyncs >= 1);
        await Task.Delay(300);
        Assert.True(created >= 2, "the receiver must have been re-created");
        Assert.True(svc.IsCapturing);
        lock (log) Assert.Contains(log, l => l.Contains("latency drift"));
    }
}

public class TimelineAdvanceTests
{
    private sealed class Clock
    {
        public double T;
        private readonly ulong _base = Ntp.FromUnixTicks100ns(DateTime.UnixEpoch.AddYears(56).Ticks - DateTime.UnixEpoch.Ticks);
        public ulong Now() => Ntp.AddSeconds(_base, T);
    }

    [Fact]
    public void Dropping_a_stale_backlog_without_advancing_leaves_the_stream_behind_for_good_and_advancing_fixes_it()
    {
        // The field log showed "lead -210 ms" for minutes after every "pump fell behind: dropped 23 frames": the dropped frames' time had passed,
        // the timeline had not, and nothing under the 250 ms resync threshold ever corrects a stream that is behind.
        const double frame = 352.0 / 44100.0;
        foreach (bool advance in new[] { false, true })
        {
            var c = new Clock();
            var tl = new SharedTimeline(44100, 352, c.Now, 777);
            for (int i = 0; i < 500; i++) { tl.TryNextFrame(false, out _); c.T += frame; }
            c.T += 23 * frame;                     // the pump stalled for 23 frames (184 ms); capture kept queueing them
            if (advance) tl.Advance(23);           // they are dropped, but their time is accounted for
            for (int i = 0; i < 500; i++) { tl.TryNextFrame(false, out _); c.T += frame; }
            if (advance) Assert.InRange(tl.LeadMs, -20, 20); else Assert.InRange(tl.LeadMs, -230, -150);
        }
    }
}
