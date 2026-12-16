namespace Kolonka.Core.Discovery;

/// <summary>Browses the LAN for AirPlay receivers.</summary>
public interface IDeviceDiscovery : IDisposable
{
    /// <summary>Raised when a new, fully resolved device appears.</summary>
    event EventHandler<AirPlayDevice>? DeviceAdded;
    /// <summary>Raised when a known device's address or TXT data changed.</summary>
    event EventHandler<AirPlayDevice>? DeviceUpdated;
    /// <summary>Raised when a device goes away (goodbye packet or TTL expiry).</summary>
    event EventHandler<AirPlayDevice>? DeviceRemoved;

    /// <summary>Currently known, resolved devices.</summary>
    IReadOnlyCollection<AirPlayDevice> Devices { get; }

    /// <summary>Starts continuous browsing. Idempotent.</summary>
    void Start();
    void Stop();

    /// <summary>One-shot: browses for <paramref name="timeout"/> and returns what was found.</summary>
    Task<IReadOnlyList<AirPlayDevice>> DiscoverAsync(TimeSpan timeout, CancellationToken ct = default);
}
