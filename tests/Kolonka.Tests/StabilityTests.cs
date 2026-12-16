using System.Diagnostics;
using System.Net;
using Kolonka.Audio;
using Kolonka.AppCore.Services;
using Kolonka.AppCore.Settings;
using Kolonka.Core.Discovery;
using Kolonka.Core.Streaming;
using Kolonka.AppCore.ViewModels;

namespace Kolonka.Tests;

[CollectionDefinition("serial", DisableParallelization = true)]
public class SerialCollection { }

[Collection("serial")] // timing/resource assertions must not see other tests' threads and handles
public class LogPolicyTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "kolonka-stab-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private static string ReadShared(string p) { using var fs = new FileStream(p, FileMode.OpenOrCreate, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); using var r = new StreamReader(fs); return r.ReadToEnd(); }
    private long DiskBytes() => Directory.Exists(_dir) ? new DirectoryInfo(_dir).GetFiles("*.log").Sum(f => f.Length) : 0;

    [Fact]
    public void Repeated_identical_lines_collapse_into_a_summary()
    {
        using var log = new RollingFileLog(_dir, new LogPolicy { MaxLinesPerSecond = 0 });
        for (int i = 0; i < 1000; i++) log.Write($"receiver timeout after {i} ms");
        log.Write("something else");
        log.Dispose();
        var text = File.ReadAllText(log.LiveFile);
        Assert.Contains("receiver timeout after 0 ms", text);
        Assert.Contains("repeated 999 more times", text);
        Assert.Contains("something else", text);
        Assert.True(File.ReadAllLines(log.LiveFile).Length <= 4);
        Assert.Equal(999, log.LinesSuppressedAsRepeats);
    }

    [Fact]
    public void Periodic_lines_that_differ_only_in_digits_are_not_collapsed()
    {
        // Regression: the 5-minute "health: ..." line looked identical to its predecessor after digit normalisation and was swallowed.
        using var log = new RollingFileLog(_dir, new LogPolicy { MaxLinesPerSecond = 0, RepeatWindow = TimeSpan.FromMilliseconds(60) });
        for (int i = 0; i < 3; i++) { log.Write($"health: up {i}m00s | handles {800 + i}"); Thread.Sleep(150); }
        log.Dispose();
        Assert.Equal(3, File.ReadAllLines(log.LiveFile).Count(l => l.Contains("health:")));
    }

    [Fact]
    public void A_flood_of_different_lines_is_rate_limited_and_reported()
    {
        using var log = new RollingFileLog(_dir, new LogPolicy { MaxLinesPerSecond = 50, BurstLines = 100 });
        for (int i = 0; i < 20_000; i++) log.Write("line " + (char)('a' + i % 26) + (char)('a' + i / 26 % 26) + (char)('a' + i / 676 % 26));
        Assert.True(log.LinesDropped > 15_000, $"dropped {log.LinesDropped}");
        Thread.Sleep(1200); // bucket refills
        log.Write("after the storm");
        log.Dispose();
        var text = File.ReadAllText(log.LiveFile);
        Assert.Contains("log overload", text);
        Assert.Contains("after the storm", text);
        Assert.True(File.ReadAllLines(log.LiveFile).Length < 600);
    }

    [Fact]
    public void Disk_use_never_exceeds_the_policy_even_with_millions_of_lines()
    {
        var policy = new LogPolicy { MaxFileBytes = 200_000, KeepFiles = 3, MaxTotalBytes = 700_000, MaxLinesPerSecond = 0, CollapseRepeats = false, MaxQueuedLines = 5000 };
        long worst = 0;
        using (var log = new RollingFileLog(_dir, policy))
        {
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < 3_000_000; i++)
            {
                log.Write("storm line " + i + " payload payload payload payload payload");
                if (i % 50_000 == 0) worst = Math.Max(worst, DiskBytes());
            }
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(60), "Write must stay cheap: " + sw.Elapsed);
            log.Flush();
            worst = Math.Max(worst, DiskBytes());
            Assert.True(log.LinesWritten > 1000);
        }
        worst = Math.Max(worst, DiskBytes());
        // live file may overshoot by one line; total cap bounds the sum of kept files
        Assert.True(worst <= policy.MaxTotalBytes + policy.MaxFileBytes, $"disk use peaked at {worst} bytes");
        Assert.True(Directory.GetFiles(_dir, "kolonka-*.log").Length <= policy.KeepFiles);
    }

    [Fact]
    public void Write_does_not_block_when_the_disk_is_slow_or_the_queue_is_full()
    {
        // A tiny queue forces drops instead of waiting; callers (audio/send threads) must never wait for I/O.
        using var log = new RollingFileLog(_dir, new LogPolicy { MaxQueuedLines = 10, MaxLinesPerSecond = 0, CollapseRepeats = false });
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 200_000; i++) log.Write("x" + i);
        Assert.True(sw.ElapsedMilliseconds < 5000, $"200k writes took {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void Old_rotated_files_are_removed_by_age()
    {
        Directory.CreateDirectory(_dir);
        var old = Path.Combine(_dir, "kolonka-20200101-000000-000.log");
        File.WriteAllText(old, "old"); File.SetLastWriteTime(old, DateTime.Now.AddDays(-60));
        var fresh = Path.Combine(_dir, "kolonka-29990101-000000-000.log");
        File.WriteAllText(fresh, "fresh");
        using var log = new RollingFileLog(_dir, new LogPolicy { RetentionDays = 14 });
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(fresh));
    }

    [Fact]
    public void Verbose_protocol_lines_stay_out_of_the_file_and_viewer_but_leave_context_on_errors()
    {
        using var sink = new RollingFileLog(_dir, new LogPolicy { MaxLinesPerSecond = 0, CollapseRepeats = false });
        var buf = new LogBuffer(50) { Sink = sink, VerboseToFile = false };
        for (int i = 0; i < 300; i++) { buf.Add($"> POST /feedback (cseq {i})"); buf.Add("< RTSP/1.0 200 OK (55 body bytes)"); buf.Add($"capture level: peak {i} dBFS"); }
        buf.Add("hello");
        Assert.Equal(new[] { "hello" }, buf.Snapshot().Select(l => l[(l.IndexOf("  ") + 2)..]).ToArray());
        Assert.Equal(LogBuffer.VerboseCapacity, buf.VerboseSnapshot().Count);
        sink.Flush();
        Assert.DoesNotContain("feedback", ReadShared(sink.LiveFile));
        buf.Add("Room: connect failed: timeout");
        sink.Dispose();
        var text = File.ReadAllText(sink.LiveFile);
        Assert.Contains("connect failed", text);
        Assert.Contains("  | ", text); // handshake trace attached to the failure
        Assert.True(File.ReadAllLines(sink.LiveFile).Length < LogBuffer.ContextLines + 10);
    }
}

public class SettingsDurabilityTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "kolonka-set-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    [Fact]
    public void Save_keeps_the_previous_good_file_as_backup_and_never_leaves_a_temp_file()
    {
        var store = new JsonSettingsStore(Path.Combine(_dir, "settings.json"));
        var s = new AppSettings { MasterVolume = 0.3 };
        store.Save(s);
        s.MasterVolume = 0.6;
        store.Save(s);
        Assert.True(File.Exists(store.BackupPath));
        Assert.False(File.Exists(store.Path + ".tmp"));
        Assert.Contains("0.3", File.ReadAllText(store.BackupPath));
        Assert.Equal(0.6, store.Load().MasterVolume);
    }

    [Fact]
    public void A_corrupt_file_is_restored_from_the_backup_and_reported()
    {
        var store = new JsonSettingsStore(Path.Combine(_dir, "settings.json"));
        store.Save(new AppSettings { MasterVolume = 0.4 });
        store.Save(new AppSettings { MasterVolume = 0.5 });
        File.WriteAllText(store.Path, "{ this is not json");
        var loaded = store.Load();
        Assert.Equal(0.4, loaded.MasterVolume);
        Assert.True(store.RecoveredFromBackup);
        Assert.NotNull(store.LastLoadError);
        Assert.True(File.Exists(store.Path + ".bad"));
    }

    [Fact]
    public void Corrupt_file_and_no_backup_gives_defaults_without_throwing()
    {
        Directory.CreateDirectory(_dir);
        var p = Path.Combine(_dir, "settings.json");
        File.WriteAllText(p, new string('x', 10));
        var store = new JsonSettingsStore(p);
        var s = store.Load();
        Assert.Equal(AppSettings.DefaultLatencySeconds, s.LatencySeconds);
        Assert.NotNull(store.LastLoadError);
        Assert.False(store.RecoveredFromBackup);
    }

    [Fact]
    public void An_oversized_settings_file_is_not_parsed()
    {
        Directory.CreateDirectory(_dir);
        var p = Path.Combine(_dir, "settings.json");
        File.WriteAllText(p, "{\"junk\":\"" + new string('a', (int)JsonSettingsStore.MaxFileBytes + 10) + "\"}");
        var store = new JsonSettingsStore(p);
        store.Load();
        Assert.NotNull(store.LastLoadError);
        Assert.IsType<InvalidDataException>(store.LastLoadError);
    }

    [Fact]
    public void A_read_only_location_makes_save_throw_but_load_still_works()
    {
        Directory.CreateDirectory(_dir);
        var blocker = Path.Combine(_dir, "file");
        File.WriteAllText(blocker, "x");
        var store = new JsonSettingsStore(Path.Combine(blocker, "settings.json")); // parent is a file
        Assert.Throws<IOException>(() => store.Save(new AppSettings()));
        Assert.NotNull(store.Load());
    }
}

public class SelfCheckAndCrashTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "kolonka-chk-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    [Fact]
    public void Self_check_passes_on_a_normal_folder_and_reports_an_unusable_one()
    {
        var ok = StartupSelfCheck.Run(_dir);
        Assert.Empty(ok.Problems);
        Assert.Contains(ok.Lines, l => l.Contains("writable"));
        Directory.CreateDirectory(_dir);
        var blocker = Path.Combine(_dir, "blocker");
        File.WriteAllText(blocker, "x");
        var bad = StartupSelfCheck.Run(Path.Combine(blocker, "data"));
        Assert.NotEmpty(bad.Problems);
    }

    [Fact]
    public void Crash_reports_are_bounded()
    {
        for (int i = 0; i < 9; i++)
        {
            Assert.NotNull(CrashReport.Write(_dir, "boom " + i, null));
            Thread.Sleep(1100);
        }
        Assert.Equal(CrashReport.Keep, Directory.GetFiles(_dir, "crash-*.txt").Length);
    }

    [Fact]
    public void Diagnostics_bundle_has_no_addresses_names_or_user_paths()
    {
        var settings = new AppSettings { VideoPlayerPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "tools", "mpv.exe") };
        settings.Devices["aa:bb:cc:dd:ee:ff"] = new DeviceSettings { Name = "Living Room HomePod" };
        var snap = ProcessMetrics.Capture();
        var text = DiagnosticsBundle.Build("1.2.3", settings, new[] { "Living Room HomePod" },
            "12:00:00  connecting Living Room HomePod at 192.168.1.20 mac aa:bb:cc:dd:ee:ff", new[] { "> GET http://10.0.0.5/info" }, snap, new[] { snap }, "engine: 1 rx");
        Assert.DoesNotContain("Living Room", text);
        Assert.DoesNotContain("192.168.1.20", text);
        Assert.DoesNotContain("10.0.0.5", text);
        Assert.DoesNotContain("aa:bb:cc:dd:ee:ff", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("version: 1.2.3", text);
        Assert.Contains("handles", text);
    }
}

public class WatchdogTests
{
    private sealed class HungSource : IAudioSource
    {
        public static int Created;
        public AudioSourceState State { get; private set; } = AudioSourceState.Stopped;
        public AudioDeviceInfo? CurrentDevice => null;
        public event EventHandler? FramesAvailable { add { } remove { } }
        public event EventHandler<string>? StatusChanged { add { } remove { } }
        public long DroppedFrames => 0;
        public void Start(string? deviceId = null) { State = AudioSourceState.Running; Interlocked.Increment(ref Created); }
        public void Stop() => State = AudioSourceState.Stopped;
        public bool TryRead(out AudioFrame frame) { frame = default!; return false; }
        public async ValueTask<AudioFrame> ReadAsync(CancellationToken ct = default) { await Task.Delay(Timeout.Infinite, ct); return default!; }
        public void Dispose() => State = AudioSourceState.Stopped;
    }

    private sealed class NullLink : IReceiverLink
    {
        public double LatencyOffsetSeconds { get; set; }
        public bool IsConnected => true;
        public event Action<LinkState, string>? LinkStateChanged { add { } remove { } }
        public void SendFrame(ReadOnlySpan<byte> encoded, uint ts) { }
        public Task SetVolumeAsync(double linear, CancellationToken ct = default) => Task.CompletedTask;
        public ReceiverStats GetStats() => new() { Connected = true };
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task A_capture_that_runs_but_delivers_nothing_is_restarted()
    {
        HungSource.Created = 0;
        var log = new List<string>();
        await using var svc = new ReceiverService(m => { lock (log) log.Add(m); }, _ => new HungSource(), (d, o, l, ct) => Task.FromResult<IReceiverLink>(new NullLink()))
        { WatchdogStall = TimeSpan.FromMilliseconds(300), WatchdogInterval = TimeSpan.FromMilliseconds(100) };
        var dev = AirPlayDevice.FromTxt("Room", "room.local", 7000, new[] { IPAddress.Parse("192.0.2.10") }, new Dictionary<string, string> { ["deviceid"] = "Room" });
        await svc.ConnectAsync(dev, 0.1, 0);
        var sw = Stopwatch.StartNew();
        while (svc.WatchdogRestarts == 0 && sw.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(50);
        Assert.True(svc.WatchdogRestarts >= 1);
        await Task.Delay(300);
        Assert.True(HungSource.Created >= 2, "a new capture source should have been started");
        lock (log) Assert.Contains(log, l => l.StartsWith("watchdog:"));
        Assert.Contains("engine:", svc.HealthSummary());
    }
}

/// <summary>Accelerated lifecycle chaos with the real view model and the real ReceiverService (tone source + in-memory links): sleep/resume,
/// network changes, IP changes, device churn, toggles. Asserts that threads, handles and memory do not grow.</summary>
[Collection("serial")]
public class ChaosSoakTests
{
    private sealed class MemLink : IReceiverLink
    {
        public double LatencyOffsetSeconds { get; set; }
        public bool IsConnected => true;
        public event Action<LinkState, string>? LinkStateChanged { add { } remove { } }
        public void SendFrame(ReadOnlySpan<byte> encoded, uint ts) { }
        public Task SetVolumeAsync(double linear, CancellationToken ct = default) => Task.CompletedTask;
        public ReceiverStats GetStats() => new() { Connected = true };
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static AirPlayDevice Dev(string name, string id, string ip) => AirPlayDevice.FromTxt(name, name + ".local", 7000, new[] { IPAddress.Parse(ip) },
        new Dictionary<string, string> { ["features"] = "0x4A7FCA00,0x3C356BD0", ["flags"] = "0x4a0c04", ["model"] = "AudioAccessory5,1", ["deviceid"] = id, ["acl"] = "0" });

    private static (int Threads, int Handles, long Heap) Measure()
    {
        for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
        using var p = Process.GetCurrentProcess();
        return (p.Threads.Count, p.HandleCount, GC.GetTotalMemory(true));
    }

    [Fact]
    public async Task Sleep_resume_network_and_device_churn_does_not_leak()
    {
        var discovery = new FakeDiscovery(); var system = new FakeSystem(); var log = new LogBuffer(200);
        await using var svc = new ReceiverService(sourceFactory: _ => new ToneSource(), linkFactory: (d, o, l, ct) => Task.FromResult<IReceiverLink>(new MemLink()));
        var settings = new SettingsService(new MemoryStore(), TimeSpan.FromMinutes(5));
        var vm = new AppViewModel(discovery, svc, settings, new FakeAudioDevices(), new FakeAutostart(), new FakeNotifier(), new ImmediateDispatcher(), log, system)
        {
            ReconnectToastDelay = TimeSpan.Zero, AutoConnectRetryDelay = TimeSpan.Zero, ResumeSettleDelay = TimeSpan.Zero,
            NetworkSettleDelay = TimeSpan.FromMilliseconds(5), DiscoveryRetryInterval = TimeSpan.FromMilliseconds(20),
        };
        await vm.StartAsync();
        var dev = Dev("Room", "AA:01", "192.0.2.10");
        discovery.Add(dev);
        var dvm = vm.Devices.First(d => d.Key == "AA:01");
        dvm.IsOn = true; await vm.WhenIdleAsync();
        Assert.Equal(DeviceUiState.Connected, dvm.State);

        async Task Round(int i)
        {
            switch (i % 5)
            {
                case 0: system.Suspend(); system.Resume(); break;
                case 1: system.Network(); await Task.Delay(15); break;
                case 2: discovery.Update(Dev("Room", "AA:01", "192.0.2." + (11 + i % 200))); break;
                case 3: discovery.Remove(dev); discovery.Add(dev); break;
                case 4: dvm.IsOn = false; await vm.WhenIdleAsync(); dvm.IsOn = true; break;
            }
            await vm.WhenIdleAsync();
            var sw = Stopwatch.StartNew();
            while (dvm.State != DeviceUiState.Connected && sw.ElapsedMilliseconds < 3000) await Task.Delay(5);
            Assert.Equal(DeviceUiState.Connected, dvm.State);
        }

        for (int i = 0; i < 25; i++) await Round(i); // warm-up
        var before = Measure();
        for (int i = 0; i < 250; i++) await Round(i);
        var after = Measure();
        await vm.ShutdownAsync();

        Assert.True(after.Threads - before.Threads <= 8, $"threads {before.Threads} -> {after.Threads}");
        Assert.True(after.Handles - before.Handles <= 40, $"handles {before.Handles} -> {after.Handles}");
        Assert.True(after.Heap - before.Heap < 6_000_000, $"managed heap +{(after.Heap - before.Heap) / 1024} KB");
        Assert.True(vm.Devices.Count <= 1);
        Assert.True(log.Snapshot().Count <= 200); // ring stays bounded
    }
}
