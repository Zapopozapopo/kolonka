namespace Kolonka.AppCore.Services;

/// <summary>
/// What the streaming engine can truthfully say about itself, derived from end-to-end progress (device callbacks, frames pumped, receiver answers) and
/// never from the control connection alone.
/// </summary>
public enum EngineState
{
    /// <summary>Nothing is connected, no capture.</summary>
    Idle,
    /// <summary>Capture is delivering and every connected receiver answers.</summary>
    Streaming,
    /// <summary>"Pause when silent" is on and nothing is playing: the stream is deliberately not sent.</summary>
    Paused,
    /// <summary>The PC's output device is not delivering audio (switched, removed, wedged, audio service restarting). The engine is rebuilding the capture.</summary>
    CaptureLost,
    /// <summary>The TCP connection looks fine but a receiver stopped answering. The engine reconnects it.</summary>
    ReceiverNotResponding,
}

/// <summary>Snapshot of <see cref="EngineState"/> with a human sentence and the receivers that are silent.</summary>
public sealed record EngineHealth(EngineState State, string? Detail, IReadOnlyCollection<string> UnresponsiveKeys)
{
    public static EngineHealth Idle { get; } = new(EngineState.Idle, null, Array.Empty<string>());

    public string Text => State switch
    {
        EngineState.Idle => "Idle",
        EngineState.Streaming => "Streaming",
        EngineState.Paused => "Paused: no sound",
        EngineState.CaptureLost => "Capture lost" + (string.IsNullOrEmpty(Detail) ? "" : ": " + Detail),
        EngineState.ReceiverNotResponding => "Receiver not responding",
        _ => "",
    };
}
