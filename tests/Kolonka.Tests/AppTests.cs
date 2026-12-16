using System.Net;
using Kolonka.Audio;
using Kolonka.AppCore.Services;
using Kolonka.AppCore.Settings;
using Kolonka.AppCore.ViewModels;
using Kolonka.Core.Discovery;
using Kolonka.Core.Streaming;
using Microsoft.Win32;

namespace Kolonka.Tests;

#region fakes

internal sealed class FakeDiscovery : IDeviceDiscovery
{
    private readonly List<AirPlayDevice> _devices = new();
    public event EventHandler<AirPlayDevice>? DeviceAdded, DeviceUpdated, DeviceRemoved;
    public IReadOnlyCollection<AirPlayDevice> Devices => _devices;
    public bool Started;
    public int StartCalls, StopCalls, FailStarts;
    public void Start() { StartCalls++; if (FailStarts > 0) { FailStarts--; throw new InvalidOperationException("no network"); } Started = true; }
    public void Stop() { StopCalls++; Started = false; }
    public void Update(AirPlayDevice d) { _devices.RemoveAll(x => x.Name == d.Name); _devices.Add(d); DeviceUpdated?.Invoke(this, d); }
    public Task<IReadOnlyList<AirPlayDevice>> DiscoverAsync(TimeSpan timeout, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<AirPlayDevice>>(_devices.ToList());
    public void Add(AirPlayDevice d) { _devices.Add(d); DeviceAdded?.Invoke(this, d); }
    public void Remove(AirPlayDevice d) { _devices.Remove(d); DeviceRemoved?.Invoke(this, d); }
    public void Dispose() { }
}

internal sealed class FakeReceivers : IReceiverService
{
    public event Action<ReceiverStatus, string>? ReceiverChanged;
    public event Action<string, string>? DeviceFailed;
    public event Action<string>? AudioStatus;
    public readonly List<string> Calls = new();
    public readonly Dictionary<string, double> Volumes = new();
    public readonly HashSet<string> Connected = new();
    public Exception? FailConnect;
    public int FailTimes = -1; // -1 = always
    public AudioOptions? Options;
    public double Master = -1;
    public bool Disposed;
    public bool IsCapturing => Connected.Count > 0;
    public double CaptureLevel { get; set; }

    public static ReceiverStatus Status(string key, LinkState s, string? msg = null) =>
        new(key, key, s, s != LinkState.Disabled, 0, 0, msg, new ReceiverStats());

    public Task<ReceiverStatus> ConnectAsync(AirPlayDevice device, double volume, double offsetMs, CancellationToken ct = default)
    {
        var key = StreamGroup.KeyOf(device);
        Calls.Add(FormattableString.Invariant($"connect {key} {volume:0.00} {offsetMs:0}"));
        if (FailConnect != null && (FailTimes < 0 || FailTimes > 0)) { if (FailTimes > 0) FailTimes--; throw FailConnect; }
        Connected.Add(key); Volumes[key] = volume;
        return Task.FromResult(Status(key, LinkState.Connected));
    }
    public Task DisconnectAsync(string key) { Calls.Add("disconnect " + key); Connected.Remove(key); return Task.CompletedTask; }
    public Task SetVolumeAsync(string key, double volume) { Calls.Add(FormattableString.Invariant($"volume {key} {volume:0.00}")); Volumes[key] = volume; return Task.CompletedTask; }
    public Task SetMasterVolumeAsync(double volume) { Master = volume; return Task.CompletedTask; }
    public void SetOffsetMs(string key, double ms) => Calls.Add(FormattableString.Invariant($"offset {key} {ms:0}"));
    public Task ConfigureAsync(AudioOptions options) { Options = options; Calls.Add("configure"); return Task.CompletedTask; }
    public IReadOnlyList<ReceiverStatus> GetStatus() => Array.Empty<ReceiverStatus>();
    public readonly List<AirPlayDevice> Updated = new();
    public void UpdateDevice(AirPlayDevice device) => Updated.Add(device);
    public ValueTask DisposeAsync() { Disposed = true; Connected.Clear(); return ValueTask.CompletedTask; }

    public void Raise(ReceiverStatus st, string why = "test") => ReceiverChanged?.Invoke(st, why);
    public void Fail(string key, string msg) => DeviceFailed?.Invoke(key, msg);
    public void Audio(string msg) => AudioStatus?.Invoke(msg);
}

internal sealed class FakeNotifier : INotifier
{
    public readonly List<string> Errors = new(), Infos = new();
    public void Info(string title, string message) => Infos.Add(title + ": " + message);
    public void Error(string title, string message) => Errors.Add(title + ": " + message);
}

internal sealed class FakeAutostart : IAutostartService
{
    public bool IsEnabled { get; private set; }
    public bool Throw;
    public void SetEnabled(bool enabled) { if (Throw) throw new UnauthorizedAccessException("denied"); IsEnabled = enabled; }
}

internal sealed class FakeAudioDevices : IAudioDeviceProvider
{
    public List<AudioDeviceInfo> List = new() { new("id-spk", "Speakers", true), new("id-hdp", "Headphones", false) };
    public IReadOnlyList<AudioDeviceInfo> ListRenderDevices() => List;
}

internal sealed class MemoryStore : ISettingsStore
{
    public AppSettings Stored = new();
    public int Saves;
    public AppSettings Load() => Stored;
    public void Save(AppSettings s) { Stored = s; Saves++; }
}

#endregion

public class SettingsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "kolonka-tests-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    [Fact]
    public void Defaults_are_sensible()
    {
        var s = new AppSettings();
        Assert.Equal(0.75, s.LatencySeconds);
        Assert.True(s.AutoConnectOnStart);
        Assert.True(s.StartMinimized);
        Assert.False(s.LaunchAtLogin);
        Assert.Null(s.SourceDeviceId);
        Assert.Equal(SilenceMode.KeepStreaming, s.Silence);
        Assert.Empty(s.Devices);
    }

    [Fact]
    public void Missing_file_gives_defaults()
    {
        var store = new JsonSettingsStore(Path.Combine(_dir, "settings.json"));
        Assert.Equal(0.75, store.Load().LatencySeconds);
    }

    [Fact]
    public void Round_trip_keeps_every_field()
    {
        var store = new JsonSettingsStore(Path.Combine(_dir, "sub", "settings.json"));
        var s = new AppSettings
        {
            LaunchAtLogin = true, AutoConnectOnStart = false, StartMinimized = false, SourceDeviceId = "dev1", LatencySeconds = 3,
            MasterVolume = 0.5, Silence = SilenceMode.PauseWhenSilent, SilenceTimeoutSeconds = 12,
        };
        s.Devices["k1"] = new DeviceSettings { Name = "Kitchen", Enabled = true, Volume = 0.3, OffsetMs = -40 };
        store.Save(s);

        var l = store.Load();
        Assert.True(l.LaunchAtLogin); Assert.False(l.AutoConnectOnStart); Assert.False(l.StartMinimized);
        Assert.Equal("dev1", l.SourceDeviceId); Assert.Equal(3, l.LatencySeconds); Assert.Equal(0.5, l.MasterVolume);
        Assert.Equal(SilenceMode.PauseWhenSilent, l.Silence); Assert.Equal(12, l.SilenceTimeoutSeconds);
        var d = Assert.Single(l.Devices);
        Assert.Equal("k1", d.Key);
        Assert.Equal(("Kitchen", true, 0.3, -40.0), (d.Value.Name, d.Value.Enabled, d.Value.Volume, d.Value.OffsetMs));
        Assert.False(File.Exists(store.Path + ".tmp"));
    }

    [Fact]
    public void Enums_are_written_as_readable_strings()
    {
        var store = new JsonSettingsStore(Path.Combine(_dir, "settings.json"));
        store.Save(new AppSettings { Silence = SilenceMode.PauseWhenSilent });
        Assert.Contains("PauseWhenSilent", File.ReadAllText(store.Path));
    }

    [Fact]
    public void Older_file_with_missing_and_unknown_fields_still_loads()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "settings.json");
        File.WriteAllText(path, """{ "version": 0, "latencySeconds": 4, "someFutureThing": {"a": 1}, "devices": { "x": { "enabled": true, "color": "red" } } }""");
        var l = new JsonSettingsStore(path).Load();
        Assert.Equal(4, l.LatencySeconds);
        Assert.True(l.AutoConnectOnStart); // default for the missing field
        Assert.Equal(AppSettings.CurrentVersion, l.Version);
        Assert.True(l.Devices["x"].Enabled);
        Assert.Equal(AppSettings.DefaultDeviceVolume, l.Devices["x"].Volume);
    }

    [Fact]
    public void Corrupt_file_is_moved_aside_and_defaults_used()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "settings.json");
        File.WriteAllText(path, "{ not json");
        var store = new JsonSettingsStore(path);
        var l = store.Load();
        Assert.Equal(0.75, l.LatencySeconds);
        Assert.NotNull(store.LastLoadError);
        Assert.True(File.Exists(path + ".bad"));
    }

    [Fact]
    public void Out_of_range_values_are_clamped()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "settings.json");
        File.WriteAllText(path, """{ "latencySeconds": 99, "masterVolume": 7, "silenceTimeoutSeconds": -3, "silence": "Bogus", "sourceDeviceId": "  ", "devices": { "a": { "volume": -1, "offsetMs": 9999 }, "b": null } }""");
        var l = new JsonSettingsStore(path).Load();
        Assert.Equal(AppSettings.MaxLatencySeconds, l.LatencySeconds);
        Assert.Equal(1, l.MasterVolume);
        Assert.Equal(1, l.SilenceTimeoutSeconds);
        Assert.Null(l.SourceDeviceId);
        Assert.Equal(0, l.Devices["a"].Volume);
        Assert.Equal(500, l.Devices["a"].OffsetMs);
        Assert.False(l.Devices.ContainsKey("b"));
    }

    [Fact]
    public void Service_debounces_and_flushes()
    {
        var store = new MemoryStore();
        using var svc = new SettingsService(store, TimeSpan.FromMinutes(5));
        svc.Current.MasterVolume = 0.2;
        svc.RequestSave(); svc.RequestSave();
        Assert.Equal(0, store.Saves);
        svc.Flush();
        Assert.Equal(1, store.Saves);
        svc.Flush(); // nothing pending
        Assert.Equal(1, store.Saves);
    }

    [Fact]
    public void Service_reports_save_failures_instead_of_throwing()
    {
        var store = new ThrowingStore();
        using var svc = new SettingsService(store, TimeSpan.FromMinutes(5));
        Exception? seen = null;
        svc.SaveFailed += e => seen = e;
        svc.RequestSave();
        svc.Flush();
        Assert.IsType<IOException>(seen);
    }

    private sealed class ThrowingStore : ISettingsStore
    {
        public AppSettings Load() => new();
        public void Save(AppSettings s) => throw new IOException("disk full");
    }
}

public class LogBufferTests
{
    [Fact]
    public void Keeps_only_the_last_N_lines_and_formats_a_timestamp()
    {
        var log = new LogBuffer(3, now: () => new DateTime(2026, 1, 2, 3, 4, 5, 6));
        for (int i = 1; i <= 5; i++) log.Add("line " + i);
        var lines = log.Snapshot();
        Assert.Equal(3, lines.Count);
        Assert.EndsWith("line 3", lines[0]);
        Assert.StartsWith("03:04:05.006", lines[0]);
        Assert.Contains("line 5", log.ToText());
    }
}

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public class AutostartTests
{
    [Fact]
    public void Registry_toggle_uses_the_given_key_and_value_and_cleans_up()
    {
        const string keyPath = @"Software\KolonkaTests\Run-" + "A1";
        try
        {
            var svc = new RegistryAutostartService(@"C:\Apps\Kolonka\Kolonka.App.exe", "KolonkaTest", keyPath);
            Assert.False(svc.IsEnabled);
            svc.SetEnabled(true);
            Assert.True(svc.IsEnabled);
            using (var k = Registry.CurrentUser.OpenSubKey(keyPath))
                Assert.Equal("\"C:\\Apps\\Kolonka\\Kolonka.App.exe\"", k!.GetValue("KolonkaTest"));
            svc.SetEnabled(false);
            Assert.False(svc.IsEnabled);
            svc.SetEnabled(false); // idempotent
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(@"Software\KolonkaTests", throwOnMissingSubKey: false); }
    }
}

public class AppViewModelTests
{
    private static AirPlayDevice Dev(string name, string id, bool pin = false) => AirPlayDevice.FromTxt(name, name + ".local", 7000,
        new[] { IPAddress.Parse("192.0.2.10") },
        new Dictionary<string, string>
        {
            ["features"] = "0x4A7FCA00,0x3C356BD0", ["flags"] = pin ? "0x4a0c0c" : "0x4a0c04", ["model"] = "AudioAccessory5,1",
            ["deviceid"] = id, ["acl"] = "0",
        });

    private sealed class Rig
    {
        public FakeDiscovery Discovery = new();
        public FakeReceivers Receivers = new();
        public FakeNotifier Notifier = new();
        public FakeAutostart Autostart = new();
        public FakeAudioDevices Audio = new();
        public MemoryStore Store = new();
        public SettingsService Settings;
        public LogBuffer Log = new();
        public AppViewModel Vm;

        public Rig(Action<AppSettings>? configure = null)
        {
            configure?.Invoke(Store.Stored);
            Settings = new SettingsService(Store, TimeSpan.FromMinutes(5));
            Vm = new AppViewModel(Discovery, Receivers, Settings, Audio, Autostart, Notifier, new ImmediateDispatcher(), Log) { ReconnectToastDelay = TimeSpan.Zero, AutoConnectRetryDelay = TimeSpan.Zero };
        }
        public async Task<DeviceViewModel> StartWithDevice(AirPlayDevice? d = null)
        {
            d ??= Dev("Kitchen", "AA:01");
            await Vm.StartAsync();
            Discovery.Add(d);
            return Vm.Devices.First(x => x.Key == StreamGroup.KeyOf(d));
        }
    }

    [Fact]
    public async Task Start_starts_discovery_and_applies_saved_options_to_the_service()
    {
        var r = new Rig(s => { s.LatencySeconds = 3; s.SourceDeviceId = "id-hdp"; s.MasterVolume = 0.6; });
        await r.Vm.StartAsync();
        Assert.True(r.Discovery.Started);
        Assert.Equal(("id-hdp", 3.0), (r.Receivers.Options!.SourceDeviceId, r.Receivers.Options.LatencySeconds));
        Assert.Equal(0.6, r.Receivers.Master);
        Assert.Equal("Headphones", r.Vm.SelectedSource!.Name);
    }

    [Fact]
    public async Task Discovered_devices_appear_live_and_removal_drops_idle_ones()
    {
        var r = new Rig();
        var d = Dev("Kitchen", "AA:01");
        await r.Vm.StartAsync();
        Assert.Empty(r.Vm.Devices);
        r.Discovery.Add(d);
        var vm = Assert.Single(r.Vm.Devices);
        Assert.Equal(DeviceUiState.Off, vm.State);
        Assert.True(vm.CanToggle);
        r.Discovery.Remove(d);
        Assert.Empty(r.Vm.Devices);
    }

    [Fact]
    public async Task Devices_that_need_a_pin_are_not_offered()
    {
        var r = new Rig();
        await r.Vm.StartAsync();
        r.Discovery.Add(Dev("Locked", "AA:02", pin: true));
        Assert.Empty(r.Vm.Devices);
    }

    [Fact]
    public async Task Toggle_on_connects_with_the_device_volume_and_remembers_the_choice()
    {
        var r = new Rig();
        var vm = await r.StartWithDevice();
        vm.Volume = 0.4; // before connecting
        vm.IsOn = true;
        await r.Vm.WhenIdleAsync();
        Assert.Contains("connect AA:01 0.40 0", r.Receivers.Calls);
        Assert.Equal(DeviceUiState.Connected, vm.State);
        Assert.Equal("Connected", vm.StatusText);
        Assert.Equal("Streaming to 1 device", r.Vm.Summary);
        r.Settings.Flush();
        Assert.True(r.Store.Stored.Devices["AA:01"].Enabled);
        Assert.Equal(0.4, r.Store.Stored.Devices["AA:01"].Volume);
    }

    [Fact]
    public async Task Toggle_off_disconnects_and_saves()
    {
        var r = new Rig();
        var vm = await r.StartWithDevice();
        vm.IsOn = true; await r.Vm.WhenIdleAsync();
        vm.IsOn = false; await r.Vm.WhenIdleAsync();
        Assert.Contains("disconnect AA:01", r.Receivers.Calls);
        Assert.Equal(DeviceUiState.Off, vm.State);
        Assert.Equal("Idle", r.Vm.Summary);
        r.Settings.Flush();
        Assert.False(r.Store.Stored.Devices["AA:01"].Enabled);
    }

    [Fact]
    public async Task Failed_connect_switches_the_toggle_back_shows_the_error_and_notifies()
    {
        var r = new Rig();
        var vm = await r.StartWithDevice();
        r.Receivers.FailConnect = new InvalidOperationException("pairing refused");
        vm.IsOn = true;
        await r.Vm.WhenIdleAsync();
        Assert.False(vm.IsOn);
        Assert.Equal(DeviceUiState.Error, vm.State);
        Assert.Equal("Error: pairing refused", vm.StatusText);
        Assert.Single(r.Notifier.Errors);
        Assert.Contains("pairing refused", r.Notifier.Errors[0]);
        r.Settings.Flush();
        Assert.False(r.Store.Stored.Devices["AA:01"].Enabled);
    }

    [Fact]
    public async Task Quick_on_off_is_serialised_and_ends_disconnected()
    {
        var r = new Rig();
        var vm = await r.StartWithDevice();
        vm.IsOn = true; vm.IsOn = false;
        await r.Vm.WhenIdleAsync();
        Assert.Empty(r.Receivers.Connected);
        Assert.Equal(DeviceUiState.Off, vm.State);
    }

    [Fact]
    public async Task Link_events_update_status_and_a_lasting_reconnect_raises_one_toast()
    {
        var r = new Rig();
        var vm = await r.StartWithDevice();
        vm.IsOn = true; await r.Vm.WhenIdleAsync();
        r.Receivers.Raise(FakeReceivers.Status("AA:01", LinkState.Reconnecting, "connection lost"));
        Assert.Equal(DeviceUiState.Reconnecting, vm.State);
        Assert.Equal("Reconnecting…", vm.StatusText);
        Assert.True(vm.IsBusy);
        Assert.Single(r.Notifier.Errors);
        r.Receivers.Raise(FakeReceivers.Status("AA:01", LinkState.Reconnecting, "again")); // same episode: no second toast
        Assert.Single(r.Notifier.Errors);
        r.Receivers.Raise(FakeReceivers.Status("AA:01", LinkState.Connected));
        Assert.Equal(DeviceUiState.Connected, vm.State);
    }

    [Fact]
    public async Task A_short_reconnect_that_recovers_before_the_delay_does_not_toast()
    {
        var r = new Rig();
        r.Vm.ReconnectToastDelay = TimeSpan.FromMilliseconds(150);
        var vm = await r.StartWithDevice();
        vm.IsOn = true; await r.Vm.WhenIdleAsync();
        r.Receivers.Raise(FakeReceivers.Status("AA:01", LinkState.Reconnecting));
        r.Receivers.Raise(FakeReceivers.Status("AA:01", LinkState.Connected));
        await Task.Delay(400);
        Assert.Empty(r.Notifier.Errors);
    }

    [Fact]
    public async Task Service_side_failure_turns_the_device_off_with_an_error()
    {
        var r = new Rig();
        var vm = await r.StartWithDevice();
        vm.IsOn = true; await r.Vm.WhenIdleAsync();
        r.Receivers.Fail("AA:01", "no route to host");
        Assert.False(vm.IsOn);
        Assert.Equal(DeviceUiState.Error, vm.State);
        Assert.Single(r.Notifier.Errors);
    }

    [Fact]
    public async Task Volume_changes_reach_the_service_only_while_connected_and_are_persisted()
    {
        var r = new Rig();
        var vm = await r.StartWithDevice();
        vm.Volume = 0.2; await r.Vm.WhenIdleAsync();
        Assert.DoesNotContain(r.Receivers.Calls, c => c.StartsWith("volume"));
        vm.IsOn = true; await r.Vm.WhenIdleAsync();
        vm.Volume = 0.25; await r.Vm.WhenIdleAsync();
        Assert.Equal(0.25, r.Receivers.Volumes["AA:01"]);
        vm.OffsetMs = 30;
        Assert.Contains("offset AA:01 30", r.Receivers.Calls);
        r.Settings.Flush();
        Assert.Equal((0.25, 30.0), (r.Store.Stored.Devices["AA:01"].Volume, r.Store.Stored.Devices["AA:01"].OffsetMs));
    }

    [Fact]
    public async Task Master_volume_is_forwarded_and_persisted()
    {
        var r = new Rig();
        await r.Vm.StartAsync();
        r.Vm.MasterVolume = 0.35; await r.Vm.WhenIdleAsync();
        Assert.Equal(0.35, r.Receivers.Master);
        r.Settings.Flush();
        Assert.Equal(0.35, r.Store.Stored.MasterVolume);
    }

    [Fact]
    public async Task Auto_connect_reconnects_remembered_devices_once_with_saved_volume()
    {
        var r = new Rig(s => s.Devices["AA:01"] = new DeviceSettings { Name = "Kitchen", Enabled = true, Volume = 0.3, OffsetMs = 20 });
        var d = Dev("Kitchen", "AA:01");
        await r.Vm.StartAsync();
        var vm = Assert.Single(r.Vm.Devices);
        Assert.Equal(DeviceUiState.Offline, vm.State); // remembered, not seen yet
        r.Discovery.Add(d);
        await r.Vm.WhenIdleAsync();
        Assert.Contains("connect AA:01 0.30 20", r.Receivers.Calls);
        Assert.Equal(DeviceUiState.Connected, vm.State);
        // vanishing and reappearing does not trigger a second automatic connect
        r.Receivers.Calls.Clear();
        r.Discovery.Remove(d); r.Discovery.Add(d); await r.Vm.WhenIdleAsync();
        Assert.DoesNotContain(r.Receivers.Calls, c => c.StartsWith("connect"));
    }

    [Fact]
    public async Task Auto_connect_off_leaves_remembered_devices_off_but_keeps_the_memory()
    {
        var r = new Rig(s => { s.AutoConnectOnStart = false; s.Devices["AA:01"] = new DeviceSettings { Enabled = true }; });
        await r.Vm.StartAsync();
        r.Discovery.Add(Dev("Kitchen", "AA:01"));
        await r.Vm.WhenIdleAsync();
        Assert.Empty(r.Receivers.Calls.Where(c => c.StartsWith("connect")));
        Assert.Equal(DeviceUiState.Off, r.Vm.Devices.Single().State);
        Assert.True(r.Settings.Current.Devices["AA:01"].Enabled);
    }

    [Fact]
    public async Task Failed_auto_connect_keeps_the_remembered_intent_for_next_time()
    {
        var r = new Rig(s => s.Devices["AA:01"] = new DeviceSettings { Enabled = true });
        r.Receivers.FailConnect = new IOException("unreachable");
        await r.Vm.StartAsync();
        r.Discovery.Add(Dev("Kitchen", "AA:01"));
        await r.Vm.WhenIdleAsync();
        Assert.Equal(DeviceUiState.Error, r.Vm.Devices.Single().State);
        Assert.True(r.Settings.Current.Devices["AA:01"].Enabled);
    }

    [Fact]
    public async Task Auto_connect_retries_a_sleeping_speaker_then_succeeds()
    {
        var r = new Rig(s => s.Devices["AA:01"] = new DeviceSettings { Enabled = true });
        r.Receivers.FailConnect = new IOException("asleep"); r.Receivers.FailTimes = 2;
        await r.Vm.StartAsync();
        r.Discovery.Add(Dev("Kitchen", "AA:01"));
        await r.Vm.WhenIdleAsync();
        Assert.Equal(3, r.Receivers.Calls.Count(c => c.StartsWith("connect")));
        Assert.Equal(DeviceUiState.Connected, r.Vm.Devices.Single().State);
        Assert.Empty(r.Notifier.Errors);
    }

    [Fact]
    public async Task Manual_connect_is_not_retried()
    {
        var r = new Rig();
        var vm = await r.StartWithDevice();
        r.Receivers.FailConnect = new IOException("no");
        vm.IsOn = true; await r.Vm.WhenIdleAsync();
        Assert.Single(r.Receivers.Calls, c => c.StartsWith("connect"));
    }

    [Fact]
    public async Task Capture_level_is_zero_unless_capturing_and_clamped()
    {
        var r = new Rig();
        var vm = await r.StartWithDevice();
        r.Receivers.CaptureLevel = 0.5; r.Vm.PollLevel();
        Assert.Equal(0, r.Vm.CaptureLevel); // nothing connected, not capturing
        vm.IsOn = true; await r.Vm.WhenIdleAsync();
        r.Receivers.CaptureLevel = 3; r.Vm.PollLevel();
        Assert.Equal(1, r.Vm.CaptureLevel);
    }

    [Fact]
    public async Task Source_latency_and_silence_changes_are_pushed_to_the_service()
    {
        var r = new Rig();
        await r.Vm.StartAsync();
        r.Vm.SelectedSource = r.Vm.Sources.First(s => s.Id == "id-hdp");
        r.Vm.LatencySeconds = 1.5;
        r.Vm.Silence = SilenceMode.PauseWhenSilent;
        r.Vm.SilenceTimeoutSeconds = 5;
        await r.Vm.WhenIdleAsync();
        Assert.Equal(new AudioOptions("id-hdp", 1.5, SilenceMode.PauseWhenSilent, 5), r.Receivers.Options);
        r.Settings.Flush();
        Assert.Equal("id-hdp", r.Store.Stored.SourceDeviceId);
        Assert.Equal(1.5, r.Store.Stored.LatencySeconds);
    }

    [Fact]
    public async Task Source_list_has_default_devices_and_tone_and_keeps_an_unplugged_selection()
    {
        var r = new Rig(s => s.SourceDeviceId = "gone");
        await r.Vm.StartAsync();
        Assert.Equal(new string?[] { null, "id-spk", "id-hdp", ToneSource.SourceId, "gone" }, r.Vm.Sources.Select(s => s.Id));
        Assert.Equal("gone", r.Vm.SelectedSource!.Id);
        r.Audio.List.RemoveAt(1);
        r.Vm.RefreshSources();
        Assert.DoesNotContain(r.Vm.Sources, s => s.Id == "id-hdp");
        Assert.Equal("gone", r.Vm.SelectedSource!.Id);
    }

    [Fact]
    public async Task Launch_at_login_calls_the_service_and_reverts_on_failure()
    {
        var r = new Rig();
        await r.Vm.StartAsync();
        r.Vm.LaunchAtLogin = true;
        Assert.True(r.Autostart.IsEnabled);
        r.Settings.Flush();
        Assert.True(r.Store.Stored.LaunchAtLogin);

        r.Autostart.Throw = true;
        r.Vm.LaunchAtLogin = false;
        Assert.True(r.Vm.LaunchAtLogin); // reverted
        Assert.Single(r.Notifier.Errors);
    }

    [Fact]
    public async Task Launch_at_login_state_comes_from_the_registry_not_the_settings_file()
    {
        var r = new Rig(s => s.LaunchAtLogin = true);
        await r.Vm.StartAsync();
        Assert.False(r.Vm.LaunchAtLogin); // user removed it in Task Manager: respected, and nothing is re-enabled
        Assert.False(r.Autostart.IsEnabled);
    }

    [Fact]
    public async Task Log_text_follows_the_buffer()
    {
        var r = new Rig();
        await r.Vm.StartAsync();
        r.Log.Add("hello from test");
        Assert.Contains("hello from test", r.Vm.LogText);
    }

    [Fact]
    public async Task Shutdown_tears_down_receivers_and_flushes_settings()
    {
        var r = new Rig();
        var vm = await r.StartWithDevice();
        vm.IsOn = true; await r.Vm.WhenIdleAsync();
        vm.Volume = 0.22; // pending debounced save
        await r.Vm.ShutdownAsync();
        Assert.True(r.Receivers.Disposed);
        Assert.False(r.Discovery.Started);
        Assert.Equal(0.22, r.Store.Stored.Devices["AA:01"].Volume);
        Assert.True(r.Store.Stored.Devices["AA:01"].Enabled); // shutting down must not forget what was on
    }
}

/// <summary>ReceiverService with a fake capture source and no receivers: capture must only run while a receiver is connected.</summary>
public class ReceiverServiceTests
{
    private sealed class CountingSource : IAudioSource
    {
        public int Starts, Disposes;
        public AudioSourceState State { get; private set; }
        public AudioDeviceInfo? CurrentDevice => null;
        public event EventHandler? FramesAvailable { add { } remove { } }
        public event EventHandler<string>? StatusChanged { add { } remove { } }
        public long DroppedFrames => 0;
        public void Start(string? deviceId = null) { Starts++; State = AudioSourceState.Running; }
        public void Stop() => State = AudioSourceState.Stopped;
        public bool TryRead(out AudioFrame frame) { frame = default!; return false; }
        public async ValueTask<AudioFrame> ReadAsync(CancellationToken ct = default) { await Task.Delay(Timeout.Infinite, ct); return default!; }
        public void Dispose() { Disposes++; State = AudioSourceState.Stopped; }
    }

    [Fact]
    public async Task No_capture_until_a_receiver_connects_and_disposal_releases_it()
    {
        var src = new CountingSource();
        await using var svc = new ReceiverService(sourceFactory: _ => src);
        await svc.ConfigureAsync(new AudioOptions(null, 2, SilenceMode.KeepStreaming, 30));
        Assert.False(svc.IsCapturing);
        Assert.Equal(0, src.Starts);
        // A receiver that cannot be reached must not leave capture running.
        var dead = AirPlayDevice.FromTxt("Nothing", null, 1, new[] { IPAddress.Loopback }, new Dictionary<string, string>());
        await Assert.ThrowsAnyAsync<Exception>(() => svc.ConnectAsync(dead, 0.1, 0));
        Assert.False(svc.IsCapturing);
        Assert.Equal(src.Starts, src.Disposes);
    }

    [Fact]
    public async Task Tone_source_produces_paced_frames_of_the_right_shape()
    {
        using var tone = new ToneSource();
        tone.Start();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        AudioFrame? last = null; uint? prevTs = null;
        for (int i = 0; i < 25; i++)
        {
            var f = await tone.ReadAsync();
            Assert.Equal(AudioFormat.FrameBytes, f.Pcm.Length);
            if (prevTs != null) Assert.Equal(prevTs.Value + 352, f.RtpTimestamp);
            prevTs = f.RtpTimestamp; last = f;
        }
        Assert.True(sw.ElapsedMilliseconds >= 150, "frames should be paced in real time (25 frames ~ 200 ms)");
        Assert.True(last!.Peak > 1000 && !last.IsSilent);
    }
}
