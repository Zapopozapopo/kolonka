using Kolonka.Audio;
using Kolonka.AppCore.Settings;
using Kolonka.Core.Discovery;
using Kolonka.Core.Streaming;

namespace Kolonka.AppCore.Services;

/// <summary>Capture/stream options that apply to every receiver.</summary>
public sealed record AudioOptions(string? SourceDeviceId, double LatencySeconds, SilenceMode Silence, int SilenceTimeoutSeconds);

/// <summary>The streaming engine as the UI sees it: capture + encode + <see cref="StreamGroup"/>. Capture runs only while at least one receiver is connected.</summary>
public interface IReceiverService : IAsyncDisposable
{
    /// <summary>Receiver link state/volume/offset changed (any thread).</summary>
    event Action<ReceiverStatus, string>? ReceiverChanged;
    /// <summary>A receiver was dropped by the service itself (e.g. could not be re-added after a latency change). Args: key, message.</summary>
    event Action<string, string>? DeviceFailed;
    /// <summary>Capture-side status text (device removed, default changed...).</summary>
    event Action<string>? AudioStatus;
    bool IsCapturing { get; }
    /// <summary>Recent capture peak 0..1 (decays), 0 when not capturing.</summary>
    double CaptureLevel { get; }
    /// <summary>Connects (pairs, sets up, records). Throws if the first connection fails; nothing is left behind then.</summary>
    Task<ReceiverStatus> ConnectAsync(AirPlayDevice device, double volume, double offsetMs, CancellationToken ct = default);
    Task DisconnectAsync(string key);
    Task SetVolumeAsync(string key, double volume);
    Task SetMasterVolumeAsync(double volume);
    void SetOffsetMs(string key, double ms);
    /// <summary>Applies source/latency/silence options. A changed source restarts capture; a changed latency reconnects the receivers.</summary>
    Task ConfigureAsync(AudioOptions options);
    IReadOnlyList<ReceiverStatus> GetStatus();
    /// <summary>A connected receiver was rediscovered with new data (IP change): use it for later reconnects. Cheap, non-blocking.</summary>
    void UpdateDevice(AirPlayDevice device);
    /// <summary>One-line engine counters for the health log and diagnostics; null when unknown.</summary>
    string? HealthSummary() => null;
    /// <summary>End-to-end state of the engine (capture, pump, receivers). Idle when nothing is connected.</summary>
    EngineHealth Health => EngineHealth.Idle;
    /// <summary>Raised (any thread) when <see cref="Health"/> changes.</summary>
    event Action<EngineHealth>? HealthChanged { add { } remove { } }
    /// <summary>The PC probably just woke up or came back (display on, unlock, resume, session reconnect): rebuild the capture and check the receivers now, with retries. Cheap, non-blocking.</summary>
    void NotifyWake(string reason) { }
    /// <summary>Records a power/session/device event for the health line ("display off", "unlock", ...).</summary>
    void NoteSystemEvent(string what) { }
}

public interface IAudioDeviceProvider
{
    IReadOnlyList<AudioDeviceInfo> ListRenderDevices();
}

public interface IAutostartService
{
    bool IsEnabled { get; }
    void SetEnabled(bool enabled);
}

public interface INotifier
{
    void Info(string title, string message);
    void Error(string title, string message);
}

public interface IUiDispatcher
{
    void Post(Action action);
}

/// <summary>Runs posted actions inline (tests, and code already on the right thread).</summary>
public sealed class ImmediateDispatcher : IUiDispatcher
{
    public void Post(Action action) => action();
}

public sealed class AudioDeviceProvider : IAudioDeviceProvider
{
    public IReadOnlyList<AudioDeviceInfo> ListRenderDevices()
    {
        try { return AudioDevices.ListRenderDevices(); }
        catch { return Array.Empty<AudioDeviceInfo>(); }
    }
}

/// <summary>Operating-system events the app reacts to. Raised on any thread; subscribers must be quick or hop to another thread.</summary>
public interface ISystemEvents
{
    /// <summary>The PC is about to sleep or hibernate.</summary>
    event Action? Suspending;
    /// <summary>The PC woke up (network may still be coming back).</summary>
    event Action? Resumed;
    /// <summary>A network address or availability changed (Wi-Fi roam, cable, VPN, IP change). Can fire in bursts.</summary>
    event Action? NetworkChanged;
    /// <summary>Informational: lock/unlock/user switch/remote session changes ("SessionLock", "SessionUnlock", ...).</summary>
    event Action<string>? SessionChanged;
    /// <summary>Display and power transitions that do not necessarily come with a suspend (see <see cref="PowerEvents"/>): the monitor turning off/on, modern-standby resume. Informational plus wake hints.</summary>
    event Action<string>? PowerEvent { add { } remove { } }
}

/// <summary>Names of <see cref="ISystemEvents.PowerEvent"/> values.</summary>
public static class PowerEvents
{
    public const string DisplayOff = "display off", DisplayOn = "display on", DisplayDimmed = "display dimmed", Suspend = "suspend", ResumeAutomatic = "resume (automatic, no user)", ResumeUser = "resume (user present)", AwayModeOn = "away mode on", AwayModeOff = "away mode off";
    /// <summary>Session events after which the audio path is likely to have changed (RDP audio redirection, fast user switching, lock screen).</summary>
    public static bool IsSessionWake(string reason) => reason is "SessionUnlock" or "ConsoleConnect" or "RemoteConnect" or "RemoteDisconnect" or "SessionLogon";
}

public sealed class NullSystemEvents : ISystemEvents
{
    public event Action<string>? PowerEvent { add { } remove { } }
    public event Action? Suspending { add { } remove { } }
    public event Action? Resumed { add { } remove { } }
    public event Action? NetworkChanged { add { } remove { } }
    public event Action<string>? SessionChanged { add { } remove { } }
}
