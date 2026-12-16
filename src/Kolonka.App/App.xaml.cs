using System.Globalization;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Data;
using Kolonka.AppCore.Services;
using Kolonka.AppCore.Settings;
using Kolonka.AppCore.ViewModels;
using Kolonka.Core.Discovery;
using Microsoft.Win32;

namespace Kolonka.App;

public partial class App : Application
{
    private const string BaseMutexName = @"Local\Kolonka.SingleInstance";
    private const string BaseShowEventName = @"Local\Kolonka.ShowPopup";
    private const string BaseQuitEventName = @"Local\Kolonka.Quit";
    // One instance per user session. Only a test run with --data-dir AND --allow-multiple gets its own names (so it never signals the real instance).
    private string _suffix = "";
    private string MutexName => BaseMutexName + _suffix;
    private string ShowEventName => BaseShowEventName + _suffix;
    private string QuitEventName => BaseQuitEventName + _suffix;
    private EventWaitHandle? _quitEvent;
    private HealthMonitor? _health;
    private SettingsService? _settingsService;

    private Mutex? _mutex;
    private EventWaitHandle? _showEvent;
    private TrayController? _tray;
    private AppViewModel? _vm;
    private PopupWindow? _popup;
    private SettingsWindow? _settingsWindow;
    private LogBuffer? _log;
    private RollingFileLog? _fileLog;
    private WindowsSystemEvents? _systemEvents;
    private AvSyncServer? _avSync;
    private bool _quitting;
    private static string VersionText =>
        System.Reflection.Assembly.GetExecutingAssembly().GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion ?? "dev";

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Headless switches used by the installer (it runs them as the installing user so the HKCU Run value lands in the right hive).
        if (e.Args.Contains("--enable-autostart") || e.Args.Contains("--remove-autostart"))
        {
            try { new RegistryAutostartService(Environment.ProcessPath ?? "Kolonka.exe").SetEnabled(e.Args.Contains("--enable-autostart")); }
            catch { /* best effort */ }
            Shutdown();
            return;
        }

        string? customDir = ArgValue(e.Args, "--data-dir");
        if (customDir != null && e.Args.Contains("--allow-multiple")) _suffix = "." + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(customDir).ToLowerInvariant())))[..12];
        if (e.Args.Contains("--quit"))
        {
            // Used by the installer before an upgrade: ask the running instance to shut down cleanly.
            try { using var q = EventWaitHandle.OpenExisting(QuitEventName); q.Set(); } catch { }
            Shutdown();
            return;
        }

        _mutex = new Mutex(true, MutexName, out bool first);
        if (!first)
        {
            // Another instance owns the tray icon: ask it to show its popup, then leave.
            try { using var ev = EventWaitHandle.OpenExisting(ShowEventName); ev.Set(); } catch { }
            _mutex.Dispose(); _mutex = null;
            Shutdown();
            return;
        }

        string dataDir = customDir ?? JsonSettingsStore.DefaultDirectory();
        _fileLog = new RollingFileLog(Path.Combine(dataDir, "logs"));
        _log = new LogBuffer(500) { Sink = _fileLog };
        _log.Add($"Kolonka {VersionText} starting (.NET {Environment.Version}, {System.Runtime.InteropServices.RuntimeInformation.OSDescription}, pid {Environment.ProcessId})");
        InstallCrashLogging(Path.Combine(dataDir, "logs"));
        var selfCheck = StartupSelfCheck.Run(dataDir);
        foreach (var line in selfCheck.Lines) _log.Add("self-check: " + line);
        // A tray app without a visible window is a candidate for Windows 11 efficiency mode (EcoQoS); keep the audio engine at normal speed.
        _log.Add("power throttling opt-out: " + (Kolonka.Audio.PlatformTuning.DisablePowerThrottling() ? "ok" : "not available"));

        DispatcherUnhandledException += (_, args) =>
        {
            _log.Add("unhandled UI exception: " + args.Exception);
            _tray?.Error("Kolonka", "Unexpected error: " + args.Exception.Message);
            args.Handled = true;
        };

        ThemeManager.Apply(this);
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        SystemEvents.SessionEnding += (_, _) => { try { _vm?.ShutdownAsync().Wait(TimeSpan.FromSeconds(4)); } catch { } };

        var store = new JsonSettingsStore(Path.Combine(dataDir, "settings.json"));
        var settings = _settingsService = new SettingsService(store);
        _tray = new TrayController();
        if (store.LastLoadError != null)
        {
            _log.Add("settings: could not read the settings file (" + store.LastLoadError.Message + "); " + (store.RecoveredFromBackup ? "restored the last good copy" : "using defaults") + ". The bad file was kept as settings.json.bad");
            _tray.Error("Kolonka settings", store.RecoveredFromBackup ? "The settings file was damaged; the last good copy was restored." : "The settings file was damaged and has been reset to defaults.");
        }
        foreach (var w in selfCheck.Problems) _tray.Error("Kolonka", w);
        _vm = new AppViewModel(new MdnsDeviceDiscovery(), new ReceiverService(_log.Add), settings, new AudioDeviceProvider(),
            new RegistryAutostartService(Environment.ProcessPath ?? "Kolonka.exe"), _tray, new WpfDispatcher(), _log, _systemEvents = new WindowsSystemEvents());

        _vm.VersionText = VersionText;
        _health = new HealthMonitor(_log.Add, TimeSpan.FromMinutes(5), () => _vm.BuildEngineSummary(), TimeSpan.FromMinutes(1));
        _vm.Health = _health;
        _popup = new PopupWindow(_vm);
        _popup.SettingsRequested += () => ShowSettings();
        _popup.LogRequested += () => ShowSettings(2);
        _popup.QuitRequested += Quit;
        _tray.Clicked += () => { if (_popup.IsVisible) _popup.HidePopup(); else if (!_popup.JustHidden) _popup.ShowNearTray(atCursor: true); };
        _tray.SettingsRequested += () => ShowSettings();
        _tray.QuitRequested += Quit;

        _vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(AppViewModel.Summary)) _tray.SetTooltip("Kolonka: " + _vm.Summary);
            if (args.PropertyName == nameof(AppViewModel.IsStreaming)) _tray.SetStreaming(_vm.IsStreaming);
            if (args.PropertyName is nameof(AppViewModel.IsStreaming) or nameof(AppViewModel.LatencySeconds) or nameof(AppViewModel.VideoTrimMs)) PublishAvSync();
        };

        _avSync = new AvSyncServer(AvSyncServer.DefaultPort, _log.Add);
        _vm.AvSync = _avSync;
        _vm.ExtensionFolder = ExtensionLocator.Find(AppContext.BaseDirectory);
        PublishAvSync();
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        _quitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, QuitEventName);
        var showEv = _showEvent; var quitEv = _quitEvent;
        new Thread(() =>
        {
            try
            {
                while (true)
                {
                    int i = WaitHandle.WaitAny(new WaitHandle[] { showEv, quitEv });
                    if (_quitting) return;
                    if (i == 0) Dispatcher.BeginInvoke(() => { if (!_quitting) _popup.ShowNearTray(atCursor: false); });
                    else Dispatcher.BeginInvoke(Quit);
                }
            }
            catch (ObjectDisposedException) { /* shutting down */ }
        }) { IsBackground = true, Name = "single-instance-listener" }.Start();

        _ = StartAsync(e.Args.Contains("--show"));
    }

    /// <summary>Everything that would otherwise vanish silently ends up in the rolling log (%APPDATA%\Kolonka\logs\kolonka.log).</summary>
    private void InstallCrashLogging(string logDir)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            var text = (args.IsTerminating ? "FATAL unhandled exception: " : "unhandled exception: ") + args.ExceptionObject;
            _log?.Add(text);
            if (args.IsTerminating) CrashReport.Write(logDir, text, _health?.History);
            _fileLog?.Dispose(); // flush and release the file before the process dies
        };
        TaskScheduler.UnobservedTaskException += (_, args) => { _log?.Add("unobserved task exception: " + args.Exception); args.SetObserved(); };
    }

    private async Task StartAsync(bool forceShow)
    {
        try
        {
            await _vm!.StartAsync();
            if (forceShow || !_vm.StartMinimized) _popup!.ShowNearTray(atCursor: false);
        }
        catch (Exception ex)
        {
            _log!.Add("start failed: " + ex);
            _tray!.Error("Kolonka could not start", ex.Message);
        }
    }

    private void ShowSettings(int tab = 0)
    {
        if (_vm == null) return;
        if (_settingsWindow == null)
        {
            _settingsWindow = new SettingsWindow(_vm);
            _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        }
        _settingsWindow.SelectTab(tab);
        _settingsWindow.Show();
        _settingsWindow.Activate();
    }

    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is not (UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.VisualStyle)) return;
        Dispatcher.BeginInvoke(() => { ThemeManager.Apply(this); _tray?.RefreshIcon(); });
    }

    private async void Quit()
    {
        if (_quitting) return;
        _quitting = true;
        _popup?.HidePopup();
        _settingsWindow?.Close();
        _tray?.SetTooltip("Kolonka: shutting down");
        _log?.Add("quit requested");
        try { if (_vm != null) await _vm.ShutdownAsync(); }
        catch (Exception ex) { _log?.Add("shutdown error: " + ex.Message); }
        Cleanup();
        Shutdown();
    }

    /// <summary>Hands the browser extension (docs/AV-SYNC-EXTENSION.md) the current state: it listens only while streaming.</summary>
    private void PublishAvSync() { if (_vm != null) _avSync?.Update(_vm.IsStreaming, _vm.VideoDelayMs); }

    private void Cleanup()
    {
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        _health?.Dispose(); _health = null;
        _avSync?.Dispose(); _avSync = null;
        _systemEvents?.Dispose(); _systemEvents = null;
        _settingsService?.Dispose(); _settingsService = null;
        _quitEvent?.Dispose(); _quitEvent = null;
        _tray?.Dispose(); _tray = null;
        _showEvent?.Dispose(); _showEvent = null;
        try { _mutex?.ReleaseMutex(); } catch { }
        _mutex?.Dispose(); _mutex = null;
        if (_fileLog != null) _log?.Add("Kolonka exited");
        _fileLog?.Dispose(); _fileLog = null;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Cleanup();
        base.OnExit(e);
    }

    private static string? ArgValue(string[] args, string name)
    {
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }
}

/// <summary>Human-readable text for <see cref="SilenceMode"/> in combo boxes.</summary>
public sealed class SilenceModeTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch
    {
        SilenceMode.KeepStreaming => "Keep streaming (most robust)",
        SilenceMode.PauseWhenSilent => "Pause sending while silent",
        _ => value?.ToString() ?? "",
    };
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
