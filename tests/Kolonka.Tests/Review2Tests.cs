using Kolonka.AppCore.Services;
using Kolonka.AppCore.Settings;
using Kolonka.Core.Streaming;
using Xunit;

namespace Kolonka.Tests;

/// <summary>Regression tests for the follow-up fixes of docs/CODE-REVIEW.md (#17, #18, #20).</summary>
public class Review2Tests
{
    [Fact]
    public void ReconnectPolicy_StableLinkRetriesImmediatelyAndResets()
    {
        var p = new ReconnectPolicy();
        Assert.Equal(TimeSpan.FromMilliseconds(500), p.OnAttemptFailed());
        Assert.Equal(TimeSpan.FromSeconds(1), p.OnAttemptFailed());
        Assert.Equal(TimeSpan.Zero, p.OnDropped(TimeSpan.FromMinutes(5)));
        Assert.Equal(TimeSpan.FromMilliseconds(500), p.Next);
    }

    [Fact]
    public void ReconnectPolicy_FlappingLinkBacksOffAndDoesNotReset()
    {
        var p = new ReconnectPolicy();
        var waits = new List<TimeSpan>();
        // the receiver accepts the session and hangs up after 250 ms, over and over
        for (int i = 0; i < 8; i++) waits.Add(p.OnDropped(TimeSpan.FromMilliseconds(250)));
        Assert.Equal(TimeSpan.FromMilliseconds(500), waits[0]);
        Assert.Equal(TimeSpan.FromSeconds(1), waits[1]);
        Assert.Equal(TimeSpan.FromSeconds(2), waits[2]);
        Assert.Equal(TimeSpan.FromSeconds(15), waits[7]);   // capped
        Assert.All(waits.Skip(5), w => Assert.True(w >= TimeSpan.FromSeconds(8)));
    }

    [Fact]
    public void LogRedactor_RemovesAddressesAndSpeakerNames()
    {
        var text = "SETUP rtsp://192.168.1.23/123 on Kitchen HomePod (Kitchen-HomePod.local) mac 7C:04:D0:11:22:33 v6 fe80::1c2a:3b4d:5e6f:7081%12 again kitchen homepod";
        var r = LogRedactor.Redact(text, new[] { "Kitchen HomePod", "Bedroom" });
        Assert.DoesNotContain("192.168", r);
        Assert.DoesNotContain("7C:04", r);
        Assert.DoesNotContain("fe80", r);
        Assert.DoesNotContain("Kitchen", r, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Speaker 1", r);
        Assert.Contains("<ip>", r);
        Assert.Contains("<mac>", r);
        Assert.Contains("SETUP rtsp://", r); // the rest of the line stays useful
    }

    [Fact]
    public void LogRedactor_NoNamesOrEmptyInput_IsSafe()
    {
        Assert.Equal("", LogRedactor.Redact(""));
        Assert.Equal("plain 12:30:05.123 text", LogRedactor.Redact("plain 12:30:05.123 text")); // timestamps are not addresses
    }

    sealed class QueueDispatcher : IUiDispatcher
    {
        public readonly Queue<Action> Pending = new();
        public void Post(Action a) => Pending.Enqueue(a);
    }

    [Fact]
    public async Task LogRefresh_IsCoalescedUnderABurst()
    {
        var ui = new QueueDispatcher();
        var log = new LogBuffer();
        var vm = new Kolonka.AppCore.ViewModels.AppViewModel(new FakeDiscovery(), new FakeReceivers(), new SettingsService(new MemoryStore(), TimeSpan.FromMinutes(5)),
            new FakeAudioDevices(), new FakeAutostart(), new FakeNotifier(), ui, log);
        await vm.StartAsync();
        while (ui.Pending.Count > 0) ui.Pending.Dequeue()();
        for (int i = 0; i < 1000; i++) log.Add("error storm " + i);
        Assert.Single(ui.Pending); // one queued rebuild instead of 1000
        ui.Pending.Dequeue()();
        Assert.Contains("error storm 999", vm.LogText);
        log.Add("after");
        Assert.Single(ui.Pending); // and a new one can be queued afterwards
    }
}
