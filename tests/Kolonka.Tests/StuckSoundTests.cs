using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using Kolonka.AppCore.Services;
using Kolonka.Audio;
using Kolonka.Core.Discovery;
using Kolonka.Core.Streaming;

namespace Kolonka.Tests;

[Collection("serial")]
public class StuckSoundTests
{
    private static readonly CaptureWatchOptions Fast = new()
    {
        CallbackStall = TimeSpan.FromSeconds(30), EndpointPoll = TimeSpan.FromMilliseconds(100), Tick = TimeSpan.FromMilliseconds(10),
        RetryDelay = TimeSpan.FromMilliseconds(50), RestartPause = TimeSpan.FromMilliseconds(20), TeardownTimeout = TimeSpan.FromMilliseconds(400),
        DeafAfter = TimeSpan.FromMilliseconds(500), DeafRestartMinInterval = TimeSpan.FromSeconds(30),
    };

    private static async Task Eventually(Func<bool> c, string what, int ms = 4000)
    {
        var sw = Stopwatch.StartNew();
        while (!c()) { if (sw.ElapsedMilliseconds > ms) throw new TimeoutException("not met: " + what); await Task.Delay(10); }
    }

    [Fact]
    public async Task A_capture_that_is_deaf_while_the_output_meter_shows_signal_is_rebuilt_once_not_in_a_loop()
    {
        // The stale-loopback state: the device still calls back (heartbeat) but delivers zeros while the video keeps rendering; a new stream fixes it.
        var be = new FakeCaptureBackend { Default = "A" };
        be.Set("A", "Headset", true);
        using var src = new WasapiLoopbackSource(backend: be, watch: Fast);
        src.Start();
        await Eventually(() => src.State == AudioSourceState.Running, "running");
        be.Meter = 0.3f;
        await Eventually(() => be.Opens >= 2, "rebuilt because the meter disagrees with the capture");
        Assert.Contains("capture is deaf", src.Health.LastRestartReason);
        Assert.Equal(1, src.Health.DeafRestarts);
        await Task.Delay(1500); // still deaf, but one rebuild per 30 s only: an exclusive-mode app must not cause a restart loop
        Assert.Equal(2, be.Opens);
    }

    [Fact]
    public async Task A_silent_meter_never_triggers_a_rebuild()
    {
        var be = new FakeCaptureBackend { Default = "A" };
        be.Set("A", "Headset", true);
        using var src = new WasapiLoopbackSource(backend: be, watch: Fast);
        src.Start();
        await Eventually(() => src.State == AudioSourceState.Running, "running");
        await Task.Delay(1200);
        Assert.Equal(1, be.Opens);
    }

    [Fact]
    public async Task A_250_ms_stall_during_music_drops_no_sound_frame()
    {
        // 31 frames = 248 ms queued behind a stalled pump, all real sound.
        var link = new CountingLink(); var log = new List<string>();
        var source = new BurstSource();
        await using var svc = new ReceiverService(m => { lock (log) log.Add(m); }, _ => source, (d, o, l, ct) => Task.FromResult<IReceiverLink>(link));
        await svc.ConnectAsync(AirPlayDevice.FromTxt("Room", "room.local", 7000, new[] { IPAddress.Parse("192.0.2.10") }, new Dictionary<string, string> { ["deviceid"] = "Room" }), 0.5, 0);
        source.Burst(31); // only now: the pump starts before the receiver is added and would hand earlier frames to nobody
        await Eventually(() => link.Frames >= 31, "all frames sent");
        Assert.Equal(0, svc.SoundBacklogDropped);
        Assert.Equal(31, link.Frames);
    }

    private sealed class CountingLink : IReceiverLink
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

    private sealed class BurstSource : IAudioSource
    {
        private readonly ConcurrentQueue<AudioFrame> _q = new();
        public void Burst(int n)
        {
            for (int i = 0; i < n; i++) { var pcm = new byte[AudioFormat.FrameBytes]; pcm[0] = 1; _q.Enqueue(new AudioFrame(pcm, (uint)(i * 352), 100, false)); }
        }
        public AudioSourceState State => AudioSourceState.Running;
        public AudioDeviceInfo? CurrentDevice => null;
        public event EventHandler? FramesAvailable { add { } remove { } }
        public event EventHandler<string>? StatusChanged { add { } remove { } }
        public long DroppedFrames => 0;
        public int QueuedFrames => _q.Count;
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
}

public class TimelineStallAndJumpTests
{
    private const double Frame = 352.0 / 44100.0;
    private sealed class Clock
    {
        public double T;
        private readonly ulong _base = Ntp.FromUnixTicks100ns(DateTime.UnixEpoch.AddYears(56).Ticks - DateTime.UnixEpoch.Ticks);
        public ulong Now() => Ntp.AddSeconds(_base, T);
    }

    [Fact]
    public void After_a_250_ms_stall_the_burst_is_sent_in_full_and_the_stream_is_back_on_the_clock_within_one_frame()
    {
        var c = new Clock(); var tl = new SharedTimeline(44100, 352, c.Now, 99);
        for (int i = 0; i < 500; i++) { Assert.True(tl.TryNextFrame(false, out _)); c.T += Frame; }
        c.T += 0.250;                                          // the pump did not run for 250 ms
        int sent = 0;
        for (int i = 0; i < 31; i++) if (tl.TryNextFrame(false, out _)) sent++; // the queued music goes out at once
        Assert.Equal(31, sent);                                // none dropped
        Assert.InRange(tl.LeadMs, -15, 15);                    // the burst covers exactly the stalled time: back on the clock with nothing lost
        Assert.False(tl.SnapIfBehind(60, out _));              // so no re-anchor (and no gap) is needed
        for (int i = 0; i < 125; i++) { tl.TryNextFrame(false, out _); c.T += Frame; }
        Assert.InRange(tl.LeadMs, -15, 15);                    // and stays there
    }

    [Fact]
    public void The_wall_clock_jumping_forward_by_hours_while_suspended_does_not_swallow_the_first_real_frames()
    {
        foreach (bool firstIsSilent in new[] { false, true })
        {
            var c = new Clock(); var tl = new SharedTimeline(44100, 352, c.Now, 5);
            for (int i = 0; i < 2000; i++) { tl.TryNextFrame(true, out _); c.T += Frame; }
            c.T += 6 * 3600;                                   // the PC slept for 6 hours; the process was frozen
            Assert.True(tl.TryNextFrame(firstIsSilent, out _), "the very first frame after the jump must be sent");
            Assert.InRange(tl.LeadMs, -20, 20);                // re-anchored on the clock at once, not after seconds
            Assert.True(tl.TryNextFrame(false, out _));        // sound is never dropped
            Assert.Equal(0, tl.AheadSkipped);
        }
    }
}
