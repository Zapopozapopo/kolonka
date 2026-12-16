namespace Kolonka.AppCore.Settings;

public enum SilenceMode
{
    /// <summary>Always send frames, silence included (most robust, ~1.4 Mbit/s per receiver).</summary>
    KeepStreaming,
    /// <summary>Stop sending frames after the system audio was silent for <see cref="AppSettings.SilenceTimeoutSeconds"/>; resumes on sound.</summary>
    PauseWhenSilent,
}

public sealed class DeviceSettings
{
    /// <summary>Last seen display name (only used to show a remembered device that is currently offline).</summary>
    public string Name { get; set; } = "";
    public bool Enabled { get; set; }
    public double Volume { get; set; } = AppSettings.DefaultDeviceVolume;
    public double OffsetMs { get; set; }
}

/// <summary>Persisted user settings (%APPDATA%\Kolonka\settings.json). Unknown fields are ignored and missing ones take defaults, so older/newer files load.</summary>
public sealed class AppSettings
{
    public const int CurrentVersion = 1;
    public const int MaxRememberedDevices = 64;
    public const double DefaultDeviceVolume = 0.15;
    public const double MinLatencySeconds = 0.005, MaxLatencySeconds = 5.0, DefaultLatencySeconds = 0.75;

    public int Version { get; set; } = CurrentVersion;
    public bool LaunchAtLogin { get; set; }
    public bool AutoConnectOnStart { get; set; } = true;
    /// <summary>true = start in the tray without showing the popup.</summary>
    public bool StartMinimized { get; set; } = true;
    /// <summary>Render device id to loopback-capture; null = the system default output (followed when it changes).</summary>
    public string? SourceDeviceId { get; set; }
    public double LatencySeconds { get; set; } = DefaultLatencySeconds;
    public double MasterVolume { get; set; } = 1.0;
    /// <summary>Video sync launcher: "auto", "vlc" or "mpv"; optional explicit player executable.</summary>
    public string VideoPlayer { get; set; } = "auto";
    public string? VideoPlayerPath { get; set; }
    /// <summary>Manual A/V trim in ms added to the computed picture delay (positive = picture waits longer). The calibrated value from "Test sync".</summary>
    public double VideoTrimMs { get; set; }
    public SilenceMode Silence { get; set; } = SilenceMode.KeepStreaming;
    public int SilenceTimeoutSeconds { get; set; } = 30;
    /// <summary>Remembered receivers by <c>StreamGroup.KeyOf</c> (device id, else name).</summary>
    public Dictionary<string, DeviceSettings> Devices { get; set; } = new();

    /// <summary>Repairs out-of-range or null values (hand-edited or older files). Returns this.</summary>
    public AppSettings Sanitize()
    {
        Version = CurrentVersion;
        LatencySeconds = double.IsFinite(LatencySeconds) ? Math.Clamp(LatencySeconds, MinLatencySeconds, MaxLatencySeconds) : DefaultLatencySeconds;
        MasterVolume = Clamp01(MasterVolume, 1.0);
        VideoPlayer = VideoPlayer?.ToLowerInvariant() is "vlc" or "mpv" ? VideoPlayer.ToLowerInvariant() : "auto";
        if (string.IsNullOrWhiteSpace(VideoPlayerPath)) VideoPlayerPath = null;
        VideoTrimMs = double.IsFinite(VideoTrimMs) ? Math.Clamp(VideoTrimMs, -2000, 2000) : 0;
        SilenceTimeoutSeconds = Math.Clamp(SilenceTimeoutSeconds, 1, 3600);
        if (!Enum.IsDefined(Silence)) Silence = SilenceMode.KeepStreaming;
        if (string.IsNullOrWhiteSpace(SourceDeviceId)) SourceDeviceId = null;
        Devices = Devices == null ? new() : new Dictionary<string, DeviceSettings>(
            Devices.Where(kv => kv.Value != null).ToDictionary(kv => kv.Key, kv => kv.Value), StringComparer.Ordinal);
        if (Devices.Count > MaxRememberedDevices) // speakers seen once and never switched on: forget the surplus so the file cannot grow without bound
            Devices = Devices.OrderByDescending(kv => kv.Value.Enabled).Take(MaxRememberedDevices).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        foreach (var d in Devices.Values)
        {
            d.Name ??= "";
            d.Volume = Clamp01(d.Volume, DefaultDeviceVolume);
            d.OffsetMs = double.IsFinite(d.OffsetMs) ? Math.Clamp(d.OffsetMs, -500, 500) : 0;
        }
        return this;
    }

    private static double Clamp01(double v, double fallback) => double.IsFinite(v) ? Math.Clamp(v, 0, 1) : fallback;
}
