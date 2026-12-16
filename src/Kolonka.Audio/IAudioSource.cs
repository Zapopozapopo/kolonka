namespace Kolonka.Audio;

public sealed record AudioDeviceInfo(string Id, string Name, bool IsDefault);

public enum AudioSourceState { Stopped, Running, WaitingForDevice }

/// <summary>A realtime source of 44.1 kHz/16-bit/stereo 352-sample <see cref="AudioFrame"/>s.</summary>
public interface IAudioSource : IDisposable
{
    AudioSourceState State { get; }
    /// <summary>Device currently captured, or null when stopped/waiting.</summary>
    AudioDeviceInfo? CurrentDevice { get; }
    /// <summary>Raised (on a background thread) each time at least one new frame was queued.</summary>
    event EventHandler? FramesAvailable;
    /// <summary>Raised when state or device changes (device removed, default changed, recovered...). Argument is a short message.</summary>
    event EventHandler<string>? StatusChanged;
    long DroppedFrames { get; }
    /// <summary>Captured frames waiting to be read (diagnostics and the backlog guard; 0 when the source has no queue).</summary>
    int QueuedFrames => 0;
    /// <summary>Liveness of the device behind the source (callback age, restarts, how long it has been down). Sources without a device report "unknown".</summary>
    AudioSourceHealth Health => AudioSourceHealth.Unknown;
    /// <summary>Longest gap between two device callbacks since the previous call (ms); 0 when the source does not know.</summary>
    double TakeMaxCallbackGapMs() => 0;
    /// <summary>Raised for events worth a log line but not a status change (device notifications, late callbacks, abandoned teardowns).</summary>
    event EventHandler<string>? Diagnostic { add { } remove { } }
    /// <summary>Starts capturing the render device with this id, or the system default (following changes) when null.</summary>
    void Start(string? deviceId = null);
    void Stop();
    bool TryRead(out AudioFrame frame);
    ValueTask<AudioFrame> ReadAsync(CancellationToken ct = default);
}
