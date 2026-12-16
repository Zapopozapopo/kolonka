using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Kolonka.Audio;
using Kolonka.AppCore.Services;
using Kolonka.AppCore.Settings;
using Kolonka.AppCore.Video;
using Kolonka.Core.Discovery;
using Kolonka.Core.Streaming;

namespace Kolonka.AppCore.ViewModels;

public sealed record SourceOption(string? Id, string Name);
public sealed record LatencyChoice(double Seconds, string Label);

/// <summary>Everything the popup and the settings window bind to. No UI types: runs under xUnit with fakes.</summary>
public sealed partial class AppViewModel : ObservableObject, IAsyncDisposable
{
    /// <summary>
    /// Playout delays offered in the UI. 2 s stays the default (measured rock solid); the lower ones trade robustness for less delay
    /// (a Wi-Fi stall longer than the delay is audible). Values below 0.5 s are accepted in settings.json but not offered; see docs/LATENCY.md.
    /// </summary>
    public static readonly IReadOnlyList<LatencyChoice> LatencyChoices = new LatencyChoice[]
    {
        new(0.5, "0.5 s: lowest delay (may glitch on weak Wi-Fi)"),
        new(0.75, "0.75 s: low delay (default)"),
        new(1.0, "1 s: low delay"),
        new(1.5, "1.5 s"),
        new(2.0, "2 s: stable"),
        new(3.0, "3 s"),
        new(4.0, "4 s"),
        new(5.0, "5 s: most robust"),
    };
    public static readonly IReadOnlyList<double> LatencyOptions = LatencyChoices.Select(c => c.Seconds).ToArray();

    /// <summary>One-line explanation for the latency selector, depending on the current value.</summary>
    public static string LatencyHintFor(double seconds) => seconds switch
    {
        < 0.1 => "Extreme: the HomePod needs about 70 ms of its own to play a packet, so below roughly 100 ms the sound may crackle or drop out. Raise it until it is clean.",
        <= 1.0 => "Low delay: sound follows the picture more closely, but a Wi-Fi hiccup longer than " + (seconds * 1000).ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " ms can cause a dropout.",
        <= 2.0 => "Balanced. Sound is about " + seconds.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " s behind the picture.",
        _ => "Most robust against Wi-Fi hiccups; sound is far behind the picture.",
    };
    public string LatencyHint => LatencyHintFor(LatencySeconds);

    /// <summary>Exact delay in milliseconds (typed by hand; clamped to the settings range). Changing it reconnects the receivers like the list does.</summary>
    public double LatencyMs
    {
        get => Math.Round(LatencySeconds * 1000, 1);
        set
        {
            if (!double.IsFinite(value)) return;
            LatencySeconds = Math.Clamp(value / 1000.0, AppSettings.MinLatencySeconds, AppSettings.MaxLatencySeconds);
            OnPropertyChanged();
        }
    }

    private readonly IDeviceDiscovery _discovery;
    private readonly IReceiverService _receivers;
    private readonly SettingsService _settings;
    private readonly IAudioDeviceProvider _audioDevices;
    private readonly IAutostartService _autostart;
    private readonly INotifier _notifier;
    private readonly IUiDispatcher _ui;
    private readonly LogBuffer _log;
    private readonly ISystemEvents _system;
    private readonly HashSet<string> _autoConnectTried = new();
    private readonly object _chainGate = new();
    private Task _tail = Task.CompletedTask;
    private bool _loading, _started;

    public ObservableCollection<DeviceViewModel> Devices { get; } = new();
    public ObservableCollection<SourceOption> Sources { get; } = new();

    [ObservableProperty] private double _masterVolume = 1.0;
    [ObservableProperty] private string _videoSource = "";
    [ObservableProperty] private string _videoStatus = "";
    [ObservableProperty] private double _videoTrimMs;
    [ObservableProperty] private string _videoPlayer = "auto";
    [ObservableProperty] private SourceOption? _selectedSource;
    [ObservableProperty] private double _latencySeconds = AppSettings.DefaultLatencySeconds;
    [ObservableProperty] private SilenceMode _silence;
    [ObservableProperty] private int _silenceTimeoutSeconds = 30;
    [ObservableProperty] private bool _launchAtLogin;
    [ObservableProperty] private bool _autoConnectOnStart = true;
    [ObservableProperty] private bool _startMinimized = true;
    [ObservableProperty] private string _summary = "Starting…";
    [ObservableProperty] private bool _isStreaming;
    [ObservableProperty] private double _captureLevel;
    public static readonly IReadOnlyList<int> SilenceTimeoutOptions = new[] { 10, 30, 60, 300 };
    /// <summary>Attempts for an automatic (start-up) connect, and the pause between them; manual toggles try once.</summary>
    public int AutoConnectAttempts { get; set; } = 3;
    public TimeSpan AutoConnectRetryDelay { get; set; } = TimeSpan.FromSeconds(4);

    /// <summary>Refreshes <see cref="CaptureLevel"/> from the service (the popup calls this on a timer while visible).</summary>
    public void PollLevel() => CaptureLevel = _receivers.IsCapturing ? Math.Clamp(_receivers.CaptureLevel, 0, 1) : 0;
    [ObservableProperty] private string? _audioMessage;
    [ObservableProperty] private string _logText = "";

    /// <summary>How long a receiver must stay in "reconnecting" before an error toast is shown.</summary>
    public TimeSpan ReconnectToastDelay { get; set; } = TimeSpan.FromSeconds(10);

    public AppViewModel(IDeviceDiscovery discovery, IReceiverService receivers, SettingsService settings, IAudioDeviceProvider audioDevices,
        IAutostartService autostart, INotifier notifier, IUiDispatcher ui, LogBuffer log, ISystemEvents? system = null, IVideoLauncher? video = null)
    {
        _discovery = discovery; _receivers = receivers; _settings = settings; _audioDevices = audioDevices;
        _autostart = autostart; _notifier = notifier; _ui = ui; _log = log; _system = system ?? new NullSystemEvents(); _video = video ?? new ProcessVideoLauncher();
    }

    private AppSettings S => _settings.Current;
    private int _logRefreshPending;
    private readonly IVideoLauncher _video;
    private void Log(string m) => _log.Add(m);

    /// <summary>The log with IP/MAC addresses and speaker names replaced, safe to paste into a public issue.</summary>
    public string SanitizedLogText() =>
        LogRedactor.Redact(_log.ToText(), Devices.Select(d => d.Name).Concat(S.Devices.Values.Select(d => d.Name)));

    // ---------------- lifecycle ----------------

    public async Task StartAsync()
    {
        if (_started) return;
        _started = true;

        _loading = true;
        VideoTrimMs = S.VideoTrimMs; VideoPlayer = S.VideoPlayer;
        MasterVolume = S.MasterVolume; LatencySeconds = S.LatencySeconds; Silence = S.Silence; SilenceTimeoutSeconds = S.SilenceTimeoutSeconds;
        AutoConnectOnStart = S.AutoConnectOnStart; StartMinimized = S.StartMinimized;
        try { LaunchAtLogin = _autostart.IsEnabled; if (LaunchAtLogin) _autostart.SetEnabled(true); /* refresh path after moves/updates */ }
        catch (Exception ex) { Log("autostart: " + ex.Message); }
        RefreshSources();
        foreach (var (key, d) in S.Devices.Where(kv => kv.Value.Enabled))
            Devices.Add(new DeviceViewModel(this, key, string.IsNullOrEmpty(d.Name) ? key : d.Name, d.Volume, d.OffsetMs) { State = DeviceUiState.Offline });
        _loading = false;

        // Coalesced: under a burst of lines (error storm) only one rebuild of the 500-line text is queued at a time.
        _log.LineAdded += _ =>
        {
            if (Interlocked.Exchange(ref _logRefreshPending, 1) == 0)
                _ui.Post(() => { Interlocked.Exchange(ref _logRefreshPending, 0); LogText = _log.ToText(); });
        };
        LogText = _log.ToText();
        _receivers.ReceiverChanged += (st, why) => _ui.Post(() => OnReceiverChanged(st, why));
        _receivers.DeviceFailed += (key, msg) => _ui.Post(() => OnDeviceFailed(key, msg));
        _receivers.AudioStatus += msg => _ui.Post(() => { AudioMessage = msg; UpdateSummary(); });
        _settings.SaveFailed += ex => Log("could not save settings: " + ex.Message);

        await _receivers.SetMasterVolumeAsync(MasterVolume).ConfigureAwait(false);
        await _receivers.ConfigureAsync(CurrentAudioOptions()).ConfigureAwait(false);

        _discovery.DeviceAdded += (_, _) => _ui.Post(Reconcile);
        _discovery.DeviceUpdated += (_, _) => _ui.Post(Reconcile);
        _discovery.DeviceRemoved += (_, _) => _ui.Post(Reconcile);
        TryStartDiscovery();
        _system.Suspending += OnSystemSuspending;
        _system.Resumed += OnSystemResumed;
        _system.NetworkChanged += OnNetworkChanged;
        _system.SessionChanged += what =>
        {
            Log("session: " + what);
            _receivers.NoteSystemEvent("session " + what);
            if (PowerEvents.IsSessionWake(what) && !_suspended && !_shutdown) _receivers.NotifyWake("session " + what);
        };
        _system.PowerEvent += OnPowerEvent;
        _receivers.HealthChanged += h => _ui.Post(() => OnEngineHealth(h));
        _ui.Post(Reconcile);
        UpdateSummary();
        Log("started");
    }

    public async Task ShutdownAsync()
    {
        _shutdown = true;
        try { _discovery.Stop(); } catch { }
        var idle = WhenIdleAsync();
        if (await Task.WhenAny(idle, Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false) != idle)
            Log("shutdown: pending connect/disconnect operations did not finish within 5 s; tearing down anyway");
        var dispose = _receivers.DisposeAsync().AsTask();
        if (await Task.WhenAny(dispose, Task.Delay(TimeSpan.FromSeconds(8))).ConfigureAwait(false) != dispose)
            Log("shutdown: receivers did not tear down within 8 s");
        _settings.Flush();
    }

    public async ValueTask DisposeAsync() => await ShutdownAsync().ConfigureAwait(false);

    /// <summary>Completes when every queued connect/disconnect/configure operation has finished.</summary>
    public Task WhenIdleAsync() { lock (_chainGate) return _tail; }

    private void Run(Func<Task> work)
    {
        lock (_chainGate)
        {
            _tail = _tail.ContinueWith(async _ =>
            {
                try { await work().ConfigureAwait(false); }
                catch (Exception ex) { Log("operation failed: " + ex.Message); }
            }, TaskScheduler.Default).Unwrap();
        }
    }

    // ---------------- discovery ----------------

    private IEnumerable<AirPlayDevice> Candidates() =>
        DeviceGrouping.CollapseGroups(_discovery.Devices.Where(d => d.CanStreamWithoutInteraction));

    private void Reconcile()
    {
        var avail = new Dictionary<string, AirPlayDevice>();
        foreach (var d in Candidates()) avail[StreamGroup.KeyOf(d)] = d;

        foreach (var (key, dev) in avail)
        {
            var vm = Devices.FirstOrDefault(x => x.Key == key);
            if (vm == null)
            {
                var ds = _settings.Device(key, dev.Name);
                vm = new DeviceViewModel(this, key, dev.Name, ds.Volume, ds.OffsetMs);
                Devices.Add(vm);
                Log($"found {dev.Name}");
            }
            var previous = vm.Device;
            vm.Name = dev.Name; vm.Device = dev; vm.IsAvailable = true;
            if (vm.IsOn && previous != null && !ReferenceEquals(previous, dev)) _receivers.UpdateDevice(dev); // new IP/TXT: later reconnects use it
            if (vm.State == DeviceUiState.Offline) vm.State = DeviceUiState.Off;
            if (S.Devices.TryGetValue(key, out var saved) && saved.Enabled && AutoConnectOnStart && _autoConnectTried.Add(key) && !vm.IsOn)
            {
                vm.SetIsOnSilently(true);
                QueueConnect(vm, persistIntent: false);
            }
        }
        foreach (var vm in Devices.Where(x => !avail.ContainsKey(x.Key)).ToList())
        {
            vm.IsAvailable = false;
            if (vm.IsOn) continue; // still connected/connecting: the link decides
            bool remembered = S.Devices.TryGetValue(vm.Key, out var ds) && ds.Enabled;
            if (remembered) vm.State = DeviceUiState.Offline; else Devices.Remove(vm);
        }
        UpdateSummary();
    }

    // ---------------- device operations ----------------

    internal void OnUserToggled(DeviceViewModel vm, bool on)
    {
        if (_loading) return;
        if (on) QueueConnect(vm, persistIntent: true);
        else QueueDisconnect(vm);
    }

    private void QueueConnect(DeviceViewModel vm, bool persistIntent, int? attemptsOverride = null)
    {
        vm.State = DeviceUiState.Connecting; vm.Detail = null;
        UpdateSummary();
        Run(async () =>
        {
            if (!vm.IsOn) return; // switched off again before it started
            if (persistIntent && vm.Device == null) { _ui.Post(() => FailConnect(vm, "device not found", persistIntent)); return; }
            if (persistIntent) { _settings.Device(vm.Key, vm.Name).Enabled = true; _settings.RequestSave(); }
            Log($"connecting {vm.Name} at {vm.Volume:P0}");
            int attempts = persistIntent ? 1 : Math.Max(1, attemptsOverride ?? AutoConnectAttempts);
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    var dev = vm.Device ?? throw new InvalidOperationException("device not found on the network"); // re-read: rediscovery may have found a new address
                    var st = await _receivers.ConnectAsync(dev, vm.Volume, vm.OffsetMs).ConfigureAwait(false);
                    _ui.Post(() =>
                    {
                        if (!vm.IsOn) return; // a later disconnect is queued behind us
                        ApplyLink(vm, st);
                        Log($"{vm.Name}: connected");
                    });
                    return;
                }
                catch (Exception ex)
                {
                    Log($"{vm.Name}: connect failed (attempt {attempt}/{attempts}): {ex.Message}");
                    if (attempt >= attempts || !vm.IsOn)
                    {
                        _ui.Post(() => FailConnect(vm, ex.Message, persistIntent));
                        return;
                    }
                    if (AutoConnectRetryDelay > TimeSpan.Zero) await Task.Delay(AutoConnectRetryDelay).ConfigureAwait(false);
                }
            }
        });
    }

    private void FailConnect(DeviceViewModel vm, string message, bool persistIntent)
    {
        vm.SetIsOnSilently(false);
        vm.State = DeviceUiState.Error; vm.Detail = message;
        if (persistIntent) { _settings.Device(vm.Key, vm.Name).Enabled = false; _settings.RequestSave(); }
        _notifier.Error("Could not connect", $"{vm.Name}: {message}");
        UpdateSummary();
    }

    private void QueueDisconnect(DeviceViewModel vm)
    {
        _settings.Device(vm.Key, vm.Name).Enabled = false; _settings.RequestSave();
        vm.State = vm.IsAvailable ? DeviceUiState.Off : DeviceUiState.Offline; vm.Detail = null;
        vm.ReconnectEpisode++;
        UpdateSummary();
        Run(async () =>
        {
            Log($"disconnecting {vm.Name}");
            await _receivers.DisconnectAsync(vm.Key).ConfigureAwait(false);
            _ui.Post(() => { if (!vm.IsAvailable && !vm.IsOn) Devices.Remove(vm); UpdateSummary(); });
        });
    }

    private void OnReceiverChanged(ReceiverStatus st, string why)
    {
        var vm = Devices.FirstOrDefault(x => x.Key == st.Key);
        if (vm == null || !vm.IsOn) return;
        if (st.State is not LinkState.Disabled) ApplyLink(vm, st);
        if (why is not ("volume" or "master volume" or "latency offset")) Log($"{vm.Name}: {st.State} ({why})");
    }

    private void ApplyLink(DeviceViewModel vm, ReceiverStatus st)
    {
        switch (st.State)
        {
            case LinkState.Connecting: vm.State = DeviceUiState.Connecting; vm.Detail = null; break;
            case LinkState.Connected: vm.State = OverlayFor(vm); vm.Detail = null; vm.ReconnectEpisode++; break;
            case LinkState.Reconnecting:
                if (vm.State != DeviceUiState.Reconnecting)
                {
                    vm.State = DeviceUiState.Reconnecting;
                    int episode = ++vm.ReconnectEpisode;
                    _ = ToastIfStillReconnectingAsync(vm, episode);
                }
                vm.Detail = st.LastMessage;
                break;
        }
        UpdateSummary();
    }

    private async Task ToastIfStillReconnectingAsync(DeviceViewModel vm, int episode)
    {
        if (ReconnectToastDelay > TimeSpan.Zero) await Task.Delay(ReconnectToastDelay).ConfigureAwait(false);
        _ui.Post(() =>
        {
            if (vm.ReconnectEpisode == episode && vm.State == DeviceUiState.Reconnecting && vm.IsOn)
                _notifier.Error("Connection lost", $"{vm.Name} is not responding; still trying to reconnect.");
        });
    }

    private void OnDeviceFailed(string key, string message)
    {
        var vm = Devices.FirstOrDefault(x => x.Key == key);
        if (vm == null) return;
        vm.SetIsOnSilently(false);
        vm.State = DeviceUiState.Error; vm.Detail = message;
        _settings.Device(key, vm.Name).Enabled = false; _settings.RequestSave();
        _notifier.Error("Receiver stopped", $"{vm.Name}: {message}");
        UpdateSummary();
    }

    internal void OnVolumeChanged(DeviceViewModel vm)
    {
        if (_loading) return;
        _settings.Device(vm.Key, vm.Name).Volume = vm.Volume; _settings.RequestSave();
        if (vm.IsOn) Run(() => _receivers.SetVolumeAsync(vm.Key, vm.Volume));
    }

    internal void OnOffsetChanged(DeviceViewModel vm)
    {
        if (_loading) return;
        _settings.Device(vm.Key, vm.Name).OffsetMs = vm.OffsetMs; _settings.RequestSave();
        if (vm.IsOn) _receivers.SetOffsetMs(vm.Key, vm.OffsetMs);
    }

    // ---------------- app-wide settings ----------------

    partial void OnMasterVolumeChanged(double value)
    {
        if (_loading) return;
        S.MasterVolume = value; _settings.RequestSave();
        Run(() => _receivers.SetMasterVolumeAsync(value));
    }

    partial void OnSelectedSourceChanged(SourceOption? value)
    {
        if (_loading || value == null) return;
        S.SourceDeviceId = value.Id; _settings.RequestSave();
        Log($"source: {value.Name}");
        QueueConfigure();
    }
    // ---------------- video sync ----------------

    /// <summary>How long the picture waits right now: playout delay + estimated system latency + trim.</summary>
    public double VideoDelayMs => LatencyBudget.TotalDelayMs(LatencySeconds, VideoTrimMs);
    public string VideoDelayText => $"Picture waits {VideoDelayMs:0} ms ({LatencySeconds * 1000:0} playout + {LatencyBudget.SystemLatencyMs:0} system estimate{(VideoTrimMs != 0 ? $" {VideoTrimMs:+0;-0} trim" : "")})";

    partial void OnVideoTrimMsChanged(double value)
    {
        OnPropertyChanged(nameof(VideoDelayText));
        if (_loading) return; S.VideoTrimMs = Math.Clamp(value, -2000, 2000); _settings.RequestSave();
    }
    partial void OnVideoPlayerChanged(string value) { if (_loading) return; S.VideoPlayer = value; _settings.RequestSave(); }

    /// <summary>Launches <see cref="VideoSource"/> (a web link or a file) in a player with the picture delayed to match the sound.</summary>
    public void PlayVideo() => LaunchVideo(VideoSource?.Trim().Trim('"') ?? "", test: false);

    /// <summary>Plays the generated flash+beep clip with the current delay, to calibrate <see cref="VideoTrimMs"/> by eye and ear.</summary>
    public void TestSync() => LaunchVideo("", test: true);

    private void LaunchVideo(string target, bool test)
    {
        try
        {
            if (!test && target.Length == 0) { VideoStatus = "Paste a video link or pick a file first."; return; }
            if (!test && !VideoCommand.IsUrl(target) && !File.Exists(target)) { VideoStatus = "That is neither a web link nor an existing file."; return; }
            var player = _video.FindPlayer(VideoPlayer, S.VideoPlayerPath);
            if (player == null) { VideoStatus = PlayerLocator.InstallHint(VideoPlayer); return; }
            if (test) target = _video.CreateTestClip();
            var cmd = _video.Launch(player, target, VideoDelayMs);
            VideoStatus = $"Started {player.Kind} with the picture waiting {VideoDelayMs:0} ms.";
            Log("video: " + LogRedactor.Redact(cmd));
        }
        catch (Exception ex) { VideoStatus = "Could not start the player: " + ex.Message; Log("video: " + ex.Message); }
    }

    partial void OnLatencySecondsChanged(double value) { OnPropertyChanged(nameof(LatencyMs)); OnPropertyChanged(nameof(LatencyHint)); OnPropertyChanged(nameof(VideoDelayText)); if (_loading) return; S.LatencySeconds = value; _settings.RequestSave(); QueueConfigure(); }
    public bool IsPauseMode => Silence == SilenceMode.PauseWhenSilent;
    partial void OnSilenceChanged(SilenceMode value) { OnPropertyChanged(nameof(IsPauseMode)); if (_loading) return; S.Silence = value; _settings.RequestSave(); QueueConfigure(); }
    partial void OnSilenceTimeoutSecondsChanged(int value) { if (_loading) return; S.SilenceTimeoutSeconds = Math.Clamp(value, 1, 3600); _settings.RequestSave(); QueueConfigure(); }
    partial void OnAutoConnectOnStartChanged(bool value) { if (_loading) return; S.AutoConnectOnStart = value; _settings.RequestSave(); }
    partial void OnStartMinimizedChanged(bool value) { if (_loading) return; S.StartMinimized = value; _settings.RequestSave(); }

    partial void OnLaunchAtLoginChanged(bool value)
    {
        if (_loading) return;
        try { _autostart.SetEnabled(value); S.LaunchAtLogin = value; _settings.RequestSave(); }
        catch (Exception ex)
        {
            _notifier.Error("Launch at login", "Could not change the setting: " + ex.Message);
            _loading = true; LaunchAtLogin = !value; _loading = false;
        }
    }

    private AudioOptions CurrentAudioOptions() => new(S.SourceDeviceId, LatencySeconds, Silence, SilenceTimeoutSeconds);
    private void QueueConfigure() { var o = CurrentAudioOptions(); Run(() => _receivers.ConfigureAsync(o)); }

    /// <summary>Re-reads the Windows render devices for the source picker (call when the popup opens).</summary>
    public void RefreshSources()
    {
        bool was = _loading; _loading = true;
        try
        {
            var wanted = S.SourceDeviceId;
            Sources.Clear();
            Sources.Add(new SourceOption(null, "System default output"));
            foreach (var d in _audioDevices.ListRenderDevices()) Sources.Add(new SourceOption(d.Id, d.Name));
            Sources.Add(new SourceOption(ToneSource.SourceId, "Test tone (diagnostic)"));
            if (wanted != null && Sources.All(s => s.Id != wanted)) Sources.Add(new SourceOption(wanted, "Unavailable device"));
            SelectedSource = Sources.First(s => s.Id == wanted);
        }
        finally { _loading = was; }
    }

    private void UpdateSummary()
    {
        int connected = Devices.Count(d => d.State == DeviceUiState.Connected);
        int up = Devices.Count(d => IsLinkUp(d.State));
        if (!_discoveryOk && !Devices.Any(d => d.IsAvailable || d.IsOn)) { IsStreaming = false; Summary = "No network, retrying…"; return; }
        // A link that is up is not proof of sound: say what is actually wrong.
        if (up > 0 && _engine.State == EngineState.CaptureLost) { IsStreaming = false; Summary = "Capture lost: restoring…"; return; }
        if (up > 0 && _engine.State == EngineState.ReceiverNotResponding) { IsStreaming = connected > 0; Summary = "Receiver not responding: reconnecting…"; return; }
        if (up > 0 && connected == 0 && _engine.State == EngineState.Paused) { IsStreaming = false; Summary = "Paused: no sound"; return; }
        IsStreaming = connected > 0;
        int busy = Devices.Count(d => d.State is DeviceUiState.Connecting or DeviceUiState.Reconnecting);
        Summary = connected + busy == 0 ? (Devices.Any(d => d.IsAvailable) ? "Idle" : "Looking for devices…")
            : busy > 0 && connected == 0 ? "Connecting…"
            : connected == 1 ? "Streaming to 1 device" : $"Streaming to {connected} devices";
    }
}
