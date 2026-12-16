using System.Diagnostics;
using Kolonka.Core.Streaming;
using Xunit;

namespace Kolonka.Tests;

/// <summary>Tests for the low-latency work (docs/LATENCY.md): metrics primitives and the lower latency bounds.</summary>
public class LatencyTests
{
    static long Ms(double ms) => (long)(ms * Stopwatch.Frequency / 1000.0);

    [Fact]
    public void Histogram_PercentilesCountAndMax()
    {
        var h = new IntervalHistogram();
        for (int i = 0; i < 990; i++) h.Record(Ms(8));
        for (int i = 0; i < 9; i++) h.Record(Ms(20));
        h.Record(Ms(150)); // beyond the 100 ms buckets: overflow, reported through MaxMs
        Assert.Equal(1000, h.Count);
        Assert.InRange(h.PercentileMs(50), 8.0, 8.2);
        Assert.InRange(h.PercentileMs(99), 8.0, 8.2);
        Assert.InRange(h.PercentileMs(99.9), 20.0, 20.2);
        Assert.InRange(h.PercentileMs(100), 149, 151);
        Assert.InRange(h.MaxMs, 149, 151);
        Assert.Equal(10, h.CountAbove(16));
        Assert.Equal(1, h.CountAbove(100));
        h.Reset();
        Assert.Equal(0, h.Count);
        Assert.Equal(0, h.PercentileMs(99));
    }

    [Fact]
    public void Histogram_EmptyAndNegativeAreSafe()
    {
        var h = new IntervalHistogram();
        Assert.Equal(0, h.MeanMs);
        h.Record(-5);
        Assert.Equal(1, h.Count);
        Assert.Equal(0, h.MaxMs);
    }

    [Fact]
    public void SyncPoint_EffectiveLatencyNeverBelow50ms_EvenWithLargeNegativeOffset()
    {
        ulong now = Ntp.Now();
        var tl = new SharedTimeline(44100, 352, () => now, 1000);
        tl.NextFrame();
        Assert.True(tl.TrySyncPoint(now, 0.3, -0.5, out var audible, out var rtpNow));
        Assert.Equal((uint)Math.Round(StreamGroup.MinLatencySeconds * 44100), rtpNow - audible);   // 0.3 - 0.5 < minimum: clamped
        Assert.True(tl.TrySyncPoint(now, 0.5, -0.25, out audible, out rtpNow));
        Assert.Equal((uint)Math.Round(0.25 * 44100), rtpNow - audible);   // normal case unchanged
    }

    [Fact]
    public void Group_AcceptsLowLatencyDownToTheMinimum()
    {
        _ = new StreamGroup(new StreamGroupOptions { LatencySeconds = StreamGroup.MinLatencySeconds });
        Assert.Throws<ArgumentOutOfRangeException>(() => new StreamGroup(new StreamGroupOptions { LatencySeconds = StreamGroup.MinLatencySeconds - 0.01 }));
    }
}

public class LatencyUiTests
{
    sealed class CountLink : IReceiverLink
    {
        public int Frames;
        public bool IsConnected => true;
        public double LatencyOffsetSeconds { get; set; }
        public event Action<LinkState, string>? LinkStateChanged { add { } remove { } }
        public void SendFrame(ReadOnlySpan<byte> encoded, uint ts) => Interlocked.Increment(ref Frames);
        public Task SetVolumeAsync(double linear, CancellationToken ct = default) => Task.CompletedTask;
        public ReceiverStats GetStats() => new() { Connected = true, PacketsSent = Frames };
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public void Choices_AreSortedUniqueIncludeTheDefaultAndFitTheSettingsRange()
    {
        var s = Kolonka.AppCore.ViewModels.AppViewModel.LatencyChoices.Select(c => c.Seconds).ToList();
        Assert.Equal(s.OrderBy(x => x), s);
        Assert.Equal(s.Count, s.Distinct().Count());
        Assert.Contains(Kolonka.AppCore.Settings.AppSettings.DefaultLatencySeconds, s);
        Assert.All(s, x => Assert.InRange(x, Kolonka.AppCore.Settings.AppSettings.MinLatencySeconds, Kolonka.AppCore.Settings.AppSettings.MaxLatencySeconds));
        Assert.Equal(0.75, Kolonka.AppCore.Settings.AppSettings.DefaultLatencySeconds);   // owner priority: lowest stable default (2 s stays offered as "Stable")
        Assert.Contains("glitch", Kolonka.AppCore.ViewModels.AppViewModel.LatencyChoices.Single(c => c.Seconds == 0.5).Label);
        Assert.DoesNotContain("glitch", Kolonka.AppCore.ViewModels.AppViewModel.LatencyChoices.Single(c => c.Seconds == 2.0).Label);
        Assert.Contains("stable", Kolonka.AppCore.ViewModels.AppViewModel.LatencyChoices.Single(c => c.Seconds == 2.0).Label);
    }

    [Fact]
    public void Settings_AcceptDownTo250ms_AndClampBelow()
    {
        var a = new Kolonka.AppCore.Settings.AppSettings { LatencySeconds = 0.25 }.Sanitize();
        Assert.Equal(0.25, a.LatencySeconds);
        var b = new Kolonka.AppCore.Settings.AppSettings { LatencySeconds = 0.001 }.Sanitize();
        Assert.Equal(Kolonka.AppCore.Settings.AppSettings.MinLatencySeconds, b.LatencySeconds);
    }

    [Fact]
    public void Hint_MentionsTheStallToleranceForLowDelay()
    {
        Assert.Contains("500 ms", Kolonka.AppCore.ViewModels.AppViewModel.LatencyHintFor(0.5));
        Assert.Contains("crackle", Kolonka.AppCore.ViewModels.AppViewModel.LatencyHintFor(0.08));
        Assert.Contains("Balanced", Kolonka.AppCore.ViewModels.AppViewModel.LatencyHintFor(2.0));
        Assert.Contains("robust", Kolonka.AppCore.ViewModels.AppViewModel.LatencyHintFor(5.0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReceiverService_PumpsFramesAndShutsDownCleanly_WithEitherPumpImplementation(bool allTunings)
    {
        var link = new CountLink();
        await using var svc = new Kolonka.AppCore.Services.ReceiverService(sourceFactory: _ => new Kolonka.AppCore.Services.ToneSource(),
            linkFactory: (d, o, l, c) => Task.FromResult<IReceiverLink>(link), tuning: allTunings ? Kolonka.Audio.PumpTuning.All : Kolonka.Audio.PumpTuning.Default);
        await svc.ConfigureAsync(new Kolonka.AppCore.Services.AudioOptions(Kolonka.AppCore.Services.ToneSource.SourceId, 0.5, Kolonka.AppCore.Settings.SilenceMode.KeepStreaming, 30));
        var dev = Kolonka.Core.Discovery.AirPlayDevice.FromTxt("Room", null, 7000, new[] { System.Net.IPAddress.Loopback }, new Dictionary<string, string> { ["deviceid"] = "r1" });
        await svc.ConnectAsync(dev, 0.1, 0);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await Task.Delay(600);
        while (link.Frames < 20 && sw.ElapsedMilliseconds < 10_000) await Task.Delay(20); // a busy CI runner starts late
        Assert.InRange(link.Frames, 20, (int)(sw.ElapsedMilliseconds / 3));                  // ~125 frames/s, paced (not a flood)
        Assert.True(svc.Group!.SendInterval.Count > 10);
        Assert.InRange(svc.Group.SendInterval.PercentileMs(50), 2, 40);
        await svc.DisconnectAsync("r1");
        int after = link.Frames;
        await Task.Delay(200);
        Assert.Equal(after, link.Frames);                       // pump really stopped
    }
}
