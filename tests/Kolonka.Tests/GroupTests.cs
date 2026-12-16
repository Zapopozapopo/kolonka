using System.Net;
using Kolonka.Core.Discovery;
using Kolonka.Core.Streaming;
using Xunit;

namespace Kolonka.Tests;

public class GroupTests
{
    /// <summary>In-process stand-in for a receiver: records every frame it is given, can fail on demand.</summary>
    sealed class FakeLink : IReceiverLink
    {
        public readonly List<(uint Ts, byte[] Payload)> Frames = new();
        public bool ThrowOnSend, Disposed, Down;
        public long Dropped;
        public double Volume = -1;
        public StreamerOptions Options = new();
        public double LatencyOffsetSeconds { get; set; }
        public bool IsConnected => !Down && !Disposed;
        public event Action<LinkState, string>? LinkStateChanged;
        public void Raise(LinkState s, string m) => LinkStateChanged?.Invoke(s, m);
        public void SendFrame(ReadOnlySpan<byte> encoded, uint ts)
        {
            if (ThrowOnSend) throw new System.Net.Sockets.SocketException();
            if (Down || Disposed) { Dropped++; return; }
            lock (Frames) Frames.Add((ts, encoded.ToArray()));
        }
        public Task SetVolumeAsync(double linear, CancellationToken ct = default) { Volume = linear; return Task.CompletedTask; }
        public ReceiverStats GetStats() => new() { Connected = IsConnected, PacketsSent = Frames.Count, DroppedWhileDown = Dropped };
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }

    sealed class Rig
    {
        public readonly Dictionary<string, List<FakeLink>> Links = new();
        public readonly HashSet<string> FailConnect = new();
        public ulong Clock = Ntp.FromUnixTicks100ns(1_700_000_000L * 10_000_000);
        public StreamGroup Group = null!;
        public static string Key(string n) => n; // DeviceId is null in tests, so the key is the name
        public FakeLink Link(string name, int generation = 0) => Links[name][generation];

        public static Rig Create(double latency = 2.0)
        {
            var r = new Rig();
            r.Group = new StreamGroup(new StreamGroupOptions
            {
                LatencySeconds = latency,
                Timeline = new SharedTimeline(clock: () => r.Clock, startTs: 1000),
                LinkFactory = (d, o, log, ct) =>
                {
                    if (r.FailConnect.Contains(d.Name)) throw new IOException("connect failed");
                    var l = new FakeLink { Options = o, Volume = o.Volume ?? -1, LatencyOffsetSeconds = o.LatencyOffsetSeconds };
                    if (!r.Links.TryGetValue(d.Name, out var list)) r.Links[d.Name] = list = new();
                    list.Add(l);
                    return Task.FromResult<IReceiverLink>(l);
                },
            });
            return r;
        }

        /// <summary>Sends n frames, advancing the fake clock by exactly one frame duration each.</summary>
        public void Pump(int n, byte tag = 1)
        {
            for (int i = 0; i < n; i++)
            {
                Group.SendFrame(new byte[] { tag, (byte)i, 3, 4 });
                Clock = Ntp.AddSeconds(Clock, 352.0 / 44100);
            }
        }
    }

    static AirPlayDevice Dev(string name, params (string, string)[] txt) =>
        AirPlayDevice.FromTxt(name, null, 7000, new[] { IPAddress.Parse("192.168.1." + (name.Length + 10)) },
            txt.ToDictionary(t => t.Item1, t => t.Item2));

    // ---------- timeline ----------

    [Fact]
    public void Timeline_AdvancesByFrameAndAnchorsOnFirstFrame()
    {
        ulong now = 5UL << 32;
        var t = new SharedTimeline(clock: () => now, startTs: 100);
        Assert.False(t.Started);
        Assert.False(t.TryRtpAt(now, out _));
        Assert.Equal(100u, t.NextFrame());
        Assert.Equal(452u, t.CurrentTs);
        Assert.True(t.TryRtpAt(Ntp.AddSeconds(now, 1.0), out var rtp));
        Assert.Equal(100u + 44100, rtp);
    }

    [Fact]
    public void Timeline_StallJumpsToWallClock_ShortLagDoesNot()
    {
        ulong now = 5UL << 32;
        var t = new SharedTimeline(clock: () => now, startTs: 0);
        t.NextFrame();
        now = Ntp.AddSeconds(now, 0.1); // 100 ms late: below the 250 ms threshold
        Assert.Equal(352u, t.NextFrame());
        Assert.Equal(0, t.GapsSkipped);
        now = Ntp.AddSeconds(now, 3.0); // stall
        var ts = t.NextFrame();
        Assert.Equal(1, t.GapsSkipped);
        Assert.InRange(ts, (uint)(3.1 * 44100) - 10, (uint)(3.1 * 44100) + 10);
    }

    [Fact]
    public void Timeline_TimestampWrapsAround()
    {
        ulong now = 5UL << 32;
        var t = new SharedTimeline(clock: () => now, startTs: uint.MaxValue - 100);
        t.NextFrame();
        Assert.Equal(unchecked((uint)(uint.MaxValue - 100 + 352)), t.CurrentTs); // wraps
        Assert.True(t.TrySyncPoint(now, 2.0, 0, out var audible, out var rtpNow));
        Assert.Equal(uint.MaxValue - 100, rtpNow);
        Assert.Equal(unchecked(rtpNow - 88200u), audible);
    }

    [Fact]
    public void SyncPoint_OffsetDelaysOrAdvancesOnlyThatDevice()
    {
        ulong now = 5UL << 32;
        var t = new SharedTimeline(clock: () => now, startTs: 50_000);
        t.NextFrame();
        t.TrySyncPoint(now, 2.0, 0, out var a0, out var n0);
        t.TrySyncPoint(now, 2.0, 0.030, out var aLate, out var n1);
        t.TrySyncPoint(now, 2.0, -0.030, out var aEarly, out var n2);
        Assert.Equal(n0, n1); Assert.Equal(n0, n2);               // same timeline for everybody
        Assert.Equal(a0 - 1323u, aLate);                          // +30 ms = 1323 samples: an older sample is audible => plays later
        Assert.Equal(a0 + 1323u, aEarly);
    }

    // ---------- fan-out ----------

    [Fact]
    public async Task FanOut_AllReceiversGetIdenticalFramesAndTimestamps()
    {
        var r = Rig.Create();
        foreach (var n in new[] { "A", "B", "C" }) await r.Group.AddDeviceAsync(Dev(n));
        r.Pump(100);
        var a = r.Link("A").Frames; var b = r.Link("B").Frames; var c = r.Link("C").Frames;
        Assert.Equal(100, a.Count);
        for (int i = 0; i < 100; i++)
        {
            Assert.Equal(1000u + 352u * (uint)i, a[i].Ts);       // one timeline, 352 samples per frame
            Assert.Equal(a[i].Ts, b[i].Ts); Assert.Equal(a[i].Ts, c[i].Ts);
            Assert.Equal(a[i].Payload, b[i].Payload); Assert.Equal(a[i].Payload, c[i].Payload); // encoded once
        }
        Assert.Equal(100, r.Group.FramesSent);
    }

    [Fact]
    public async Task AllLinksReceiveTheSameSharedTimelineInstance()
    {
        var r = Rig.Create();
        await r.Group.AddDeviceAsync(Dev("A")); await r.Group.AddDeviceAsync(Dev("B"));
        Assert.Same(r.Group.Timeline, r.Link("A").Options.Timeline);
        Assert.Same(r.Group.Timeline, r.Link("B").Options.Timeline);
    }

    [Fact]
    public async Task LateJoiner_ContinuesTheRunningTimeline()
    {
        var r = Rig.Create();
        await r.Group.AddDeviceAsync(Dev("A"));
        r.Pump(50);
        await r.Group.AddDeviceAsync(Dev("B"));
        r.Pump(50);
        var b = r.Link("B").Frames;
        Assert.Equal(50, b.Count);
        Assert.Equal(1000u + 352u * 50, b[0].Ts);                  // not restarted at the start value
        Assert.Equal(r.Link("A").Frames[50].Ts, b[0].Ts);          // same ts as A's frame 50
        Assert.Equal(100, r.Link("A").Frames.Count);                // A never noticed
    }

    // ---------- offsets / volume ----------

    [Fact]
    public async Task LatencyOffset_InitialAndRuntime_ClampedAndPerDevice()
    {
        var r = Rig.Create();
        await r.Group.AddDeviceAsync(Dev("A"), latencyOffsetMs: 30);
        await r.Group.AddDeviceAsync(Dev("B"));
        Assert.Equal(0.030, r.Link("A").Options.LatencyOffsetSeconds, 6);
        Assert.Equal(0.030, r.Link("A").LatencyOffsetSeconds, 6);
        Assert.Equal(0, r.Link("B").LatencyOffsetSeconds);

        r.Group.SetLatencyOffsetMs(Rig.Key("B"), -45);
        Assert.Equal(-0.045, r.Link("B").LatencyOffsetSeconds, 6);
        Assert.Equal(0.030, r.Link("A").LatencyOffsetSeconds, 6);   // other device untouched
        r.Group.SetLatencyOffsetMs(Rig.Key("B"), 99_999);
        Assert.Equal(0.5, r.Link("B").LatencyOffsetSeconds, 6);     // clamped to MaxOffsetMs
        Assert.Equal(500, r.Group.GetStatus(Rig.Key("B")).LatencyOffsetMs);
    }

    [Fact]
    public async Task Volume_IsDeviceTimesMaster_AndOnlyTouchesTheTargetedDevice()
    {
        var r = Rig.Create();
        await r.Group.AddDeviceAsync(Dev("A"), volume: 0.5);
        await r.Group.AddDeviceAsync(Dev("B"), volume: 1.0);
        Assert.Equal(0.5, r.Link("A").Volume, 6);
        await r.Group.SetVolumeAsync(Rig.Key("B"), 0.2);
        Assert.Equal(0.2, r.Link("B").Volume, 6);
        Assert.Equal(0.5, r.Link("A").Volume, 6);
        await r.Group.SetMasterVolumeAsync(0.5);
        Assert.Equal(0.25, r.Link("A").Volume, 6);
        Assert.Equal(0.1, r.Link("B").Volume, 6);
        // devices added later and reconnects see the master volume too
        await r.Group.AddDeviceAsync(Dev("C"), volume: 0.4);
        Assert.Equal(0.2, r.Link("C").Options.Volume!.Value, 6);
    }

    [Fact]
    public void GroupLatencyTooLow_IsRejected() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new StreamGroup(new StreamGroupOptions { LatencySeconds = 0.001 }));

    // ---------- runtime add / remove / enable ----------

    [Fact]
    public async Task Disable_StopsOnlyThatDevice_EnableResumesOnTheSameTimeline()
    {
        var r = Rig.Create();
        await r.Group.AddDeviceAsync(Dev("A")); await r.Group.AddDeviceAsync(Dev("B"));
        r.Pump(20);
        await r.Group.SetEnabledAsync(Rig.Key("A"), false);
        Assert.True(r.Link("A").Disposed);
        Assert.Equal(LinkState.Disabled, r.Group.GetStatus(Rig.Key("A")).State);
        r.Pump(20);
        Assert.Equal(20, r.Link("A").Frames.Count);                 // got nothing while disabled
        Assert.Equal(40, r.Link("B").Frames.Count);                 // B never interrupted
        await r.Group.SetEnabledAsync(Rig.Key("A"), true);
        r.Pump(20);
        var a2 = r.Link("A", 1).Frames;
        Assert.Equal(20, a2.Count);
        Assert.Equal(r.Link("B").Frames[40].Ts, a2[0].Ts);          // rejoined at the shared position
        Assert.Equal(LinkState.Connected, r.Group.GetStatus(Rig.Key("A")).State);
    }

    [Fact]
    public async Task Disabled_KeepsItsSettings()
    {
        var r = Rig.Create();
        await r.Group.AddDeviceAsync(Dev("A"), volume: 0.3, latencyOffsetMs: 20);
        await r.Group.SetEnabledAsync(Rig.Key("A"), false);
        await r.Group.SetEnabledAsync(Rig.Key("A"), true);
        Assert.Equal(0.3, r.Link("A", 1).Options.Volume!.Value, 6);
        Assert.Equal(0.020, r.Link("A", 1).Options.LatencyOffsetSeconds, 6);
    }

    [Fact]
    public async Task Remove_DisposesLinkAndDropsMember()
    {
        var r = Rig.Create();
        await r.Group.AddDeviceAsync(Dev("A")); await r.Group.AddDeviceAsync(Dev("B"));
        await r.Group.RemoveDeviceAsync(Rig.Key("A"));
        Assert.True(r.Link("A").Disposed);
        Assert.Single(r.Group.GetStatus());
        r.Pump(10);
        Assert.Equal(10, r.Link("B").Frames.Count);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => r.Group.SetVolumeAsync(Rig.Key("A"), 0.1));
    }

    [Fact]
    public async Task AddDuplicate_Throws_AndFailedConnect_LeavesNoMember()
    {
        var r = Rig.Create();
        await r.Group.AddDeviceAsync(Dev("A"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => r.Group.AddDeviceAsync(Dev("A")));
        r.FailConnect.Add("B");
        await Assert.ThrowsAsync<IOException>(() => r.Group.AddDeviceAsync(Dev("B")));
        Assert.Single(r.Group.GetStatus());
        r.Pump(5);
        Assert.Equal(5, r.Link("A").Frames.Count);
    }

    [Fact]
    public async Task EnableFailure_KeepsDeviceDisabled_OthersContinue()
    {
        var r = Rig.Create();
        await r.Group.AddDeviceAsync(Dev("A")); await r.Group.AddDeviceAsync(Dev("B"));
        await r.Group.SetEnabledAsync(Rig.Key("A"), false);
        r.FailConnect.Add("A");
        await Assert.ThrowsAsync<IOException>(() => r.Group.SetEnabledAsync(Rig.Key("A"), true));
        var st = r.Group.GetStatus(Rig.Key("A"));
        Assert.Equal(LinkState.Disabled, st.State); Assert.False(st.Enabled);
        r.Pump(5);
        Assert.Equal(5, r.Link("B").Frames.Count);
    }

    // ---------- failure isolation / events ----------

    [Fact]
    public async Task OneReceiverThrowing_DoesNotDisturbTheOthers()
    {
        var r = Rig.Create();
        foreach (var n in new[] { "A", "B", "C" }) await r.Group.AddDeviceAsync(Dev(n));
        r.Link("B").ThrowOnSend = true;
        r.Pump(30);
        Assert.Equal(30, r.Link("A").Frames.Count);
        Assert.Equal(30, r.Link("C").Frames.Count);
        Assert.Empty(r.Link("B").Frames);
        Assert.Equal(30, r.Group.SendErrors);
        Assert.Equal(r.Link("A").Frames.Select(f => f.Ts), r.Link("C").Frames.Select(f => f.Ts)); // timeline unaffected
    }

    [Fact]
    public async Task OneReceiverDown_ThenBack_OthersKeepContinuousTimeline()
    {
        var r = Rig.Create();
        await r.Group.AddDeviceAsync(Dev("A")); await r.Group.AddDeviceAsync(Dev("B"));
        r.Pump(10);
        r.Link("A").Down = true;
        r.Link("A").Raise(LinkState.Reconnecting, "disconnected: test");
        r.Pump(40);
        r.Link("A").Down = false;
        r.Link("A").Raise(LinkState.Connected, "reconnected");
        r.Pump(10);
        var b = r.Link("B").Frames;
        Assert.Equal(60, b.Count);
        for (int i = 1; i < b.Count; i++) Assert.Equal(b[i - 1].Ts + 352, b[i].Ts); // no gaps, no jumps for B
        var a = r.Link("A").Frames;
        Assert.Equal(20, a.Count);                                    // missed the 40 while down, on the same timestamps afterwards
        Assert.Equal(b[50].Ts, a[10].Ts);
        Assert.Equal(40, r.Link("A").Dropped);
        Assert.Equal(0, r.Group.SendErrors);
    }

    [Fact]
    public async Task StateEvents_AreRaisedPerReceiver_WithStats()
    {
        var r = Rig.Create();
        var events = new List<(ReceiverStatus S, string Why)>();
        r.Group.ReceiverChanged += (s, w) => { lock (events) events.Add((s, w)); };
        await r.Group.AddDeviceAsync(Dev("A")); await r.Group.AddDeviceAsync(Dev("B"));
        r.Pump(5);
        events.Clear();
        r.Link("B").Raise(LinkState.Reconnecting, "disconnected: lost");
        var e = Assert.Single(events);
        Assert.Equal(Rig.Key("B"), e.S.Key);
        Assert.Equal(LinkState.Reconnecting, e.S.State);
        Assert.Equal("disconnected: lost", e.S.LastMessage);
        Assert.Equal(5, e.S.Stats.PacketsSent);
        Assert.Equal(LinkState.Connected, r.Group.GetStatus(Rig.Key("A")).State);
        r.Link("B").Raise(LinkState.Connected, "reconnected");
        Assert.Equal(LinkState.Connected, events.Last().S.State);
    }

    [Fact]
    public async Task Dispose_TearsEveryReceiverDown()
    {
        var r = Rig.Create();
        await r.Group.AddDeviceAsync(Dev("A")); await r.Group.AddDeviceAsync(Dev("B"));
        await r.Group.DisposeAsync();
        Assert.True(r.Link("A").Disposed && r.Link("B").Disposed);
        r.Pump(3); // no throw after dispose
    }

    // ---------- device grouping (stereo pairs) ----------

    [Fact]
    public void CollapseGroups_KeepsOnlyTheLeaderOfAPair()
    {
        var left = Dev("Left", ("pgid", "G1"), ("igl", "0"));
        var right = Dev("Right", ("pgid", "G1"), ("igl", "1"));
        var solo = Dev("Kitchen");
        var other = Dev("Bedroom", ("pgid", "G2")); // alone in its group: kept
        var r = DeviceGrouping.CollapseGroups(new[] { left, right, solo, other });
        Assert.Equal(new[] { "Right", "Kitchen", "Bedroom" }, r.Select(d => d.Name));
        Assert.True(right.IsGroupLeader); Assert.Equal("G1", left.ParentGroupId);
    }

    [Fact]
    public void CollapseGroups_NoLeaderFlag_PicksDeterministically()
    {
        var b = Dev("B", ("pgid", "G")); var a = Dev("A", ("pgid", "G"));
        Assert.Equal("A", Assert.Single(DeviceGrouping.CollapseGroups(new[] { b, a })).Name);
    }
}
