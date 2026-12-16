using System.Diagnostics;
using System.Net;
using Kolonka.Audio;
using Kolonka.Audio.Encoding;
using Kolonka.AppCore.Services;
using Kolonka.AppCore.Settings;
using Kolonka.AppCore.ViewModels;
using Kolonka.Core.Discovery;
using Kolonka.Core.Streaming;

namespace Kolonka.Tests;

public class SendPathTests
{
    [Fact]
    public void Fast_alac_encoder_is_bit_identical_to_the_reference_bit_writer()
    {
        var enc = new AlacVerbatimEncoder();
        var rnd = new Random(7);
        var pcm = new byte[AudioFormat.FrameBytes];
        var a = new byte[enc.MaxEncodedSize];
        var b = new byte[enc.MaxEncodedSize];
        for (int round = 0; round < 200; round++)
        {
            if (round == 0) Array.Clear(pcm); else if (round == 1) Array.Fill(pcm, (byte)0xFF); else rnd.NextBytes(pcm);
            int na = enc.Encode(pcm, a), nb = enc.EncodeReference(pcm, b);
            Assert.Equal(nb, na);
            Assert.Equal(b.AsSpan(0, nb).ToArray(), a.AsSpan(0, na).ToArray());
        }
    }

    [Fact]
    public void Span_packet_build_equals_the_allocating_build()
    {
        var key = new byte[32]; new Random(3).NextBytes(key);
        var payload = new byte[1412]; new Random(4).NextBytes(payload);
        using var b1 = new AudioPacketBuilder(key, 99);
        using var b2 = new AudioPacketBuilder(key, 99);
        var slot = new byte[AudioPacketBuilder.PacketSize(1500)];
        for (ushort i = 0; i < 5; i++)
        {
            var p1 = b1.Build(i, (uint)(1000 + i * 352), payload, i == 0);
            int n = b2.Build(i, (uint)(1000 + i * 352), payload, i == 0, slot);
            Assert.Equal(p1, slot.AsSpan(0, n).ToArray());
            Assert.Equal(payload, AudioPacketBuilder.Open(key, slot.AsSpan(0, n)));
        }
        Assert.Throws<ArgumentException>(() => b2.Build(0, 0, payload, false, new byte[100]));
    }
}

public class RollingFileLogTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "kolonka-log-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    [Fact]
    public void Writes_timestamped_lines_and_creates_missing_directories()
    {
        using var log = new RollingFileLog(Path.Combine(_dir, "a", "logs"));
        log.Write("hello");
        log.Write("world");
        log.Dispose();
        var lines = File.ReadAllLines(log.LiveFile);
        Assert.Equal(2, lines.Length);
        Assert.EndsWith("  hello", lines[0]);
        Assert.Matches(@"^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3}  ", lines[0]);
    }

    [Fact]
    public void Rotates_by_size_and_keeps_only_the_newest_files()
    {
        var t = new DateTime(2026, 1, 1, 10, 0, 0);
        using var log = new RollingFileLog(_dir, maxFileBytes: 2048, keepFiles: 3, now: () => t = t.AddMilliseconds(5));
        for (int i = 0; i < 400; i++) log.Write(new string('x', 100) + i);
        log.Dispose();
        Assert.Equal(3, Directory.GetFiles(_dir, "kolonka-*.log").Length);
        Assert.True(File.Exists(log.LiveFile));
        Assert.True(new FileInfo(log.LiveFile).Length < 4096);
    }

    [Fact]
    public void Starts_a_new_file_when_the_day_changes()
    {
        var t = new DateTime(2026, 1, 1, 23, 59, 59);
        using var log = new RollingFileLog(_dir, new LogPolicy { MaxLinesPerSecond = 0 }, () => t);
        log.Write("day one");
        log.Flush();
        t = t.AddSeconds(2);
        log.Write("day two");
        log.Dispose();
        Assert.Single(Directory.GetFiles(_dir, "kolonka-*.log"));
        var live = File.ReadAllText(log.LiveFile);
        Assert.Contains("day two", live);
        Assert.DoesNotContain("day one", live);
    }

    [Fact]
    public void Concurrent_writers_do_not_lose_or_interleave_lines()
    {
        using var log = new RollingFileLog(_dir, maxFileBytes: 50_000_000); // legacy shape: no dedup, no rate limit
        Parallel.For(0, 8, w => { for (int i = 0; i < 500; i++) log.Write($"w{w} line {i}"); });
        log.Dispose();
        var lines = File.ReadAllLines(log.LiveFile);
        Assert.Equal(4000, lines.Length);
        Assert.All(lines, l => Assert.Matches(@"  w\d line \d+$", l));
    }

    [Fact]
    public void An_unwritable_location_never_throws()
    {
        // A file where the directory should be.
        Directory.CreateDirectory(_dir);
        var blocker = Path.Combine(_dir, "blocker");
        File.WriteAllText(blocker, "x");
        using var log = new RollingFileLog(Path.Combine(blocker, "logs"));
        log.Write("still fine");
    }

    [Fact]
    public void Log_buffer_forwards_to_the_rolling_sink()
    {
        using var sink = new RollingFileLog(_dir);
        var buf = new LogBuffer(10) { Sink = sink };
        buf.Add("one");
        sink.Dispose();
        Assert.Contains("one", File.ReadAllText(sink.LiveFile));
    }
}

internal sealed class FakeSystem : ISystemEvents
{
    public event Action? Suspending, Resumed, NetworkChanged;
    public event Action<string>? SessionChanged;
    public void Suspend() => Suspending?.Invoke();
    public void Resume() => Resumed?.Invoke();
    public void Network() => NetworkChanged?.Invoke();
    public void Session(string s) => SessionChanged?.Invoke(s);
}

public class LifecycleTests
{
    private static AirPlayDevice Dev(string name, string id, string ip = "192.0.2.10") => AirPlayDevice.FromTxt(name, name + ".local", 7000,
        new[] { IPAddress.Parse(ip) },
        new Dictionary<string, string>
        {
            ["features"] = "0x4A7FCA00,0x3C356BD0", ["flags"] = "0x4a0c04", ["model"] = "AudioAccessory5,1", ["deviceid"] = id, ["acl"] = "0",
        });

    private sealed class Rig
    {
        public readonly FakeDiscovery Discovery = new();
        public readonly FakeReceivers Receivers = new();
        public readonly FakeNotifier Notifier = new();
        public readonly FakeSystem System = new();
        public readonly MemoryStore Store = new();
        public readonly SettingsService Settings;
        public readonly LogBuffer Log = new();
        public readonly AppViewModel Vm;

        public Rig()
        {
            Settings = new SettingsService(Store, TimeSpan.FromMinutes(5));
            Vm = new AppViewModel(Discovery, Receivers, Settings, new FakeAudioDevices(), new FakeAutostart(), Notifier, new ImmediateDispatcher(), Log, System)
            {
                ReconnectToastDelay = TimeSpan.Zero, AutoConnectRetryDelay = TimeSpan.Zero,
                ResumeSettleDelay = TimeSpan.Zero, NetworkSettleDelay = TimeSpan.FromMilliseconds(40), DiscoveryRetryInterval = TimeSpan.FromMilliseconds(30),
            };
        }

        public async Task<DeviceViewModel> ConnectedDevice(string name = "Kitchen", string id = "AA:01")
        {
            await Vm.StartAsync();
            Discovery.Add(Dev(name, id));
            var vm = Vm.Devices.First(x => x.Key == id);
            vm.IsOn = true;
            await Vm.WhenIdleAsync();
            Assert.Equal(DeviceUiState.Connected, vm.State);
            return vm;
        }
    }

    private static async Task Eventually(Func<bool> cond, int ms = 3000)
    {
        var sw = Stopwatch.StartNew();
        while (!cond()) { if (sw.ElapsedMilliseconds > ms) throw new TimeoutException("condition not met"); await Task.Delay(10); }
    }

    [Fact]
    public async Task Suspend_tears_receivers_down_but_keeps_the_saved_intent()
    {
        var r = new Rig();
        var vm = await r.ConnectedDevice();
        r.System.Suspend();
        Assert.True(r.Vm.IsSuspended);
        Assert.Contains("disconnect AA:01", r.Receivers.Calls);
        Assert.Empty(r.Receivers.Connected);
        Assert.False(vm.IsOn);
        Assert.False(r.Discovery.Started);
        Assert.True(r.Settings.Current.Devices["AA:01"].Enabled); // still remembered as "on"
        Assert.Empty(r.Notifier.Errors);
    }

    [Fact]
    public async Task Resume_rediscovers_and_reconnects_the_speakers_that_were_on()
    {
        var r = new Rig();
        var vm = await r.ConnectedDevice();
        r.System.Suspend();
        r.Receivers.Calls.Clear();
        r.System.Resume();
        await Eventually(() => vm.State == DeviceUiState.Connected);
        Assert.True(vm.IsOn);
        Assert.True(r.Discovery.Started);
        Assert.Contains(r.Receivers.Calls, c => c.StartsWith("connect AA:01"));
        Assert.False(r.Vm.IsSuspended);
        Assert.Empty(r.Notifier.Errors);
    }

    [Fact]
    public async Task Resume_keeps_retrying_while_the_network_comes_back()
    {
        var r = new Rig();
        var vm = await r.ConnectedDevice();
        r.System.Suspend();
        r.Receivers.Calls.Clear();
        r.Receivers.FailConnect = new IOException("network unreachable"); r.Receivers.FailTimes = 4;
        r.System.Resume();
        try { await Eventually(() => vm.State == DeviceUiState.Connected); } catch (TimeoutException) { throw new Exception(string.Join(" / ", r.Receivers.Calls) + " ## " + r.Log.ToText() + " ## state " + vm.State); }
        Assert.Equal(5, r.Receivers.Calls.Count(c => c.StartsWith("connect AA:01")));
        Assert.Empty(r.Notifier.Errors);
    }

    [Fact]
    public async Task Resume_gives_up_after_the_attempts_with_one_error_but_remembers_the_speaker()
    {
        var r = new Rig();
        r.Vm.ResumeConnectAttempts = 3;
        var vm = await r.ConnectedDevice();
        r.System.Suspend();
        r.Receivers.Calls.Clear();
        r.Receivers.FailConnect = new IOException("unreachable");
        r.System.Resume();
        await Eventually(() => vm.State == DeviceUiState.Error);
        Assert.Equal(3, r.Receivers.Calls.Count(c => c.StartsWith("connect AA:01")));
        Assert.Single(r.Notifier.Errors);
        Assert.False(vm.IsOn);
        Assert.True(r.Settings.Current.Devices["AA:01"].Enabled);
    }

    [Fact]
    public async Task A_speaker_the_user_never_had_on_is_not_started_by_resume()
    {
        var r = new Rig();
        await r.Vm.StartAsync();
        r.Discovery.Add(Dev("Kitchen", "AA:01"));
        r.System.Suspend();
        r.System.Resume();
        await Task.Delay(100);
        Assert.DoesNotContain(r.Receivers.Calls, c => c.StartsWith("connect"));
    }

    [Fact]
    public async Task A_burst_of_network_events_restarts_discovery_once()
    {
        var r = new Rig();
        await r.Vm.StartAsync();
        int starts = r.Discovery.StartCalls, stops = r.Discovery.StopCalls;
        for (int i = 0; i < 6; i++) { r.System.Network(); await Task.Delay(5); }
        await Eventually(() => r.Discovery.StartCalls == starts + 1);
        await Task.Delay(150);
        Assert.Equal(starts + 1, r.Discovery.StartCalls);
        Assert.Equal(stops + 1, r.Discovery.StopCalls);
        Assert.True(r.Discovery.Started);
    }

    [Fact]
    public async Task Network_events_while_the_pc_sleeps_are_ignored()
    {
        var r = new Rig();
        await r.Vm.StartAsync();
        r.System.Suspend();
        int starts = r.Discovery.StartCalls;
        r.System.Network();
        await Task.Delay(150);
        Assert.Equal(starts, r.Discovery.StartCalls);
    }

    [Fact]
    public async Task Discovery_that_cannot_start_is_retried_and_the_ui_says_so()
    {
        var r = new Rig();
        r.Discovery.FailStarts = 2;
        await r.Vm.StartAsync(); // must not throw
        Assert.False(r.Vm.IsDiscoveryHealthy);
        Assert.Equal("No network, retrying…", r.Vm.Summary);
        await Eventually(() => r.Vm.IsDiscoveryHealthy);
        Assert.True(r.Discovery.Started);
        Assert.Equal(3, r.Discovery.StartCalls);
        Assert.NotEqual("No network, retrying…", r.Vm.Summary);
        r.Discovery.Add(Dev("Kitchen", "AA:01"));
        Assert.Single(r.Vm.Devices);
    }

    [Fact]
    public async Task A_rediscovered_address_is_pushed_to_the_running_receiver()
    {
        var r = new Rig();
        await r.ConnectedDevice();
        var moved = Dev("Kitchen", "AA:01", "192.0.2.77");
        r.Discovery.Update(moved);
        Assert.Contains(r.Receivers.Updated, d => d.PreferredAddress!.ToString() == "192.0.2.77");
        Assert.Equal(DeviceUiState.Connected, r.Vm.Devices[0].State);
    }

    [Fact]
    public async Task Session_changes_are_only_logged()
    {
        var r = new Rig();
        var vm = await r.ConnectedDevice();
        r.System.Session("SessionLock");
        Assert.Contains("session: SessionLock", r.Log.ToText());
        Assert.Equal(DeviceUiState.Connected, vm.State);
    }
}

public class ServiceRobustnessTests
{
    private sealed class FakeLink : IReceiverLink
    {
        public int Frames;
        public AirPlayDevice? Updated;
        public bool Disposed;
        public double LatencyOffsetSeconds { get; set; }
        public bool IsConnected => !Disposed;
        public event Action<LinkState, string>? LinkStateChanged { add { } remove { } }
        public void SendFrame(ReadOnlySpan<byte> encoded, uint ts) => Interlocked.Increment(ref Frames);
        public Task SetVolumeAsync(double linear, CancellationToken ct = default) => Task.CompletedTask;
        public ReceiverStats GetStats() => new() { Connected = IsConnected, PacketsSent = Frames };
        public void UpdateDevice(AirPlayDevice device) => Updated = device;
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }

    private sealed class Tracking
    {
        public readonly List<FakeLink> Links = new();
        public int SourcesCreated, SourcesDisposed;
        public ReceiverLinkFactory Factory => (d, o, log, ct) => { var l = new FakeLink(); lock (Links) Links.Add(l); return Task.FromResult<IReceiverLink>(l); };
        public Func<string?, IAudioSource> Source => id =>
        {
            Interlocked.Increment(ref SourcesCreated);
            return new DisposeCountingTone(() => Interlocked.Increment(ref SourcesDisposed));
        };
    }

    private sealed class DisposeCountingTone : IAudioSource
    {
        private readonly ToneSource _inner = new();
        private readonly Action _onDispose;
        public DisposeCountingTone(Action onDispose) => _onDispose = onDispose;
        public AudioSourceState State => _inner.State;
        public AudioDeviceInfo? CurrentDevice => _inner.CurrentDevice;
        public event EventHandler? FramesAvailable { add { } remove { } }
        public event EventHandler<string>? StatusChanged { add { _inner.StatusChanged += value; } remove { _inner.StatusChanged -= value; } }
        public long DroppedFrames => 0;
        public void Start(string? deviceId = null) => _inner.Start(deviceId);
        public void Stop() => _inner.Stop();
        public bool TryRead(out AudioFrame frame) => _inner.TryRead(out frame);
        public ValueTask<AudioFrame> ReadAsync(CancellationToken ct = default) => _inner.ReadAsync(ct);
        public void Dispose() { _inner.Dispose(); _onDispose(); }
    }

    private static AirPlayDevice Dev(string name) => AirPlayDevice.FromTxt(name, name + ".local", 7000, new[] { IPAddress.Parse("192.0.2.10") },
        new Dictionary<string, string> { ["deviceid"] = name });

    [Fact]
    public async Task Repeated_connect_disconnect_cycles_release_everything()
    {
        var t = new Tracking();
        await using var svc = new ReceiverService(sourceFactory: t.Source, linkFactory: t.Factory);
        await svc.ConfigureAsync(new AudioOptions(null, 2, SilenceMode.KeepStreaming, 30));
        var d = Dev("Room");

        async Task Cycle()
        {
            await svc.ConnectAsync(d, 0.1, 0);
            Assert.True(svc.IsCapturing);
            await Task.Delay(25);
            await svc.DisconnectAsync("Room");
            Assert.False(svc.IsCapturing);
        }

        for (int i = 0; i < 5; i++) await Cycle(); // warm up pools/JIT
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        int threadsBefore = Process.GetCurrentProcess().Threads.Count;
        long memBefore = GC.GetTotalMemory(true);

        for (int i = 0; i < 80; i++) await Cycle();

        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        int threadsAfter = Process.GetCurrentProcess().Threads.Count;
        long memAfter = GC.GetTotalMemory(true);
        Assert.Equal(t.SourcesCreated, t.SourcesDisposed);
        Assert.All(t.Links, l => Assert.True(l.Disposed));
        Assert.Equal(85, t.Links.Count);
        Assert.True(t.Links.Skip(5).Sum(l => (long)l.Frames) > 0, "frames should have reached the links");
        // One leaked thread per cycle would add 80; allow noise from the thread pool and parallel test classes.
        Assert.True(threadsAfter - threadsBefore < 30, $"threads grew from {threadsBefore} to {threadsAfter}");
        Assert.True(memAfter - memBefore < 8_000_000, $"managed heap grew by {(memAfter - memBefore) / 1024} KB");
    }

    [Fact]
    public async Task Changing_the_latency_or_source_repeatedly_does_not_leak_sources()
    {
        var t = new Tracking();
        await using var svc = new ReceiverService(sourceFactory: t.Source, linkFactory: t.Factory);
        await svc.ConfigureAsync(new AudioOptions(null, 2, SilenceMode.KeepStreaming, 30));
        await svc.ConnectAsync(Dev("Room"), 0.1, 0);
        for (int i = 0; i < 10; i++)
        {
            await svc.ConfigureAsync(new AudioOptions(i % 2 == 0 ? "x" : null, 2, SilenceMode.KeepStreaming, 30)); // restart capture
            await svc.ConfigureAsync(new AudioOptions(i % 2 == 0 ? "x" : null, 1 + i % 2, SilenceMode.KeepStreaming, 30)); // rebuild group
        }
        Assert.True(svc.IsCapturing);
        await svc.DisconnectAsync("Room");
        Assert.Equal(t.SourcesCreated, t.SourcesDisposed);
        Assert.All(t.Links, l => Assert.True(l.Disposed));
    }

    private sealed class FlakySource : IAudioSource
    {
        private readonly ToneSource _tone = new();
        private int _calls;
        public AudioSourceState State => _tone.State;
        public AudioDeviceInfo? CurrentDevice => null;
        public event EventHandler? FramesAvailable { add { } remove { } }
        public event EventHandler<string>? StatusChanged { add { } remove { } }
        public long DroppedFrames => 0;
        public void Start(string? deviceId = null) => _tone.Start();
        public void Stop() => _tone.Stop();
        public bool TryRead(out AudioFrame frame) { frame = default!; return false; }
        public ValueTask<AudioFrame> ReadAsync(CancellationToken ct = default)
            => Interlocked.Increment(ref _calls) == 3 ? throw new InvalidOperationException("device glitch") : _tone.ReadAsync(ct);
        public void Dispose() => _tone.Dispose();
    }

    [Fact]
    public async Task The_pump_survives_a_failing_source_and_keeps_feeding_the_receivers()
    {
        var t = new Tracking();
        var status = new List<string>();
        await using var svc = new ReceiverService(sourceFactory: _ => new FlakySource(), linkFactory: t.Factory);
        svc.AudioStatus += status.Add;
        await svc.ConnectAsync(Dev("Room"), 0.1, 0);
        await Task.Delay(1500);
        var link = t.Links.Single();
        int atFailure = link.Frames;
        Assert.True(atFailure >= 2);
        await Task.Delay(500);
        Assert.True(link.Frames > atFailure + 20, "frames should flow again after the glitch");
        Assert.Contains(status, s => s.Contains("glitch"));
    }

    [Fact]
    public async Task Rediscovered_device_data_reaches_the_live_link()
    {
        var t = new Tracking();
        await using var svc = new ReceiverService(sourceFactory: t.Source, linkFactory: t.Factory);
        await svc.ConnectAsync(Dev("Room"), 0.1, 0);
        var moved = AirPlayDevice.FromTxt("Room", "Room.local", 7000, new[] { IPAddress.Parse("192.0.2.99") }, new Dictionary<string, string> { ["deviceid"] = "Room" });
        svc.UpdateDevice(moved);
        Assert.Equal("192.0.2.99", t.Links.Single().Updated!.PreferredAddress!.ToString());
    }
}
