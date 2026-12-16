using System.Net;
using System.Net.Sockets;

namespace Kolonka.Core.Discovery;

/// <summary>An AirPlay receiver found via <c>_airplay._tcp</c>.</summary>
public sealed record AirPlayDevice
{
    /// <summary>mDNS instance name (the friendly name shown to users).</summary>
    public required string Name { get; init; }
    public string? HostName { get; init; }
    public int Port { get; init; }
    public IReadOnlyList<IPAddress> IPv4Addresses { get; init; } = Array.Empty<IPAddress>();
    public IReadOnlyList<IPAddress> IPv6Addresses { get; init; } = Array.Empty<IPAddress>();
    /// <summary>Raw TXT key/value pairs (keys lower-cased).</summary>
    public IReadOnlyDictionary<string, string> Txt { get; init; } = new Dictionary<string, string>();

    public ulong Features { get; init; }
    public long Flags { get; init; }
    public string? Model { get; init; }
    public string? DeviceId { get; init; }
    /// <summary>Ed25519 public key, hex (TXT <c>pk</c>).</summary>
    public string? PublicKey { get; init; }
    /// <summary>Pairing identity (TXT <c>pi</c>).</summary>
    public string? PairingId { get; init; }
    public string? GroupId { get; init; }
    /// <summary>TXT <c>pgid</c>: id of the group (e.g. HomePod stereo pair / room) this device belongs to, if any.</summary>
    public string? ParentGroupId => Txt.TryGetValue("pgid", out var v) && v.Length > 0 ? v : null;
    /// <summary>TXT <c>igl</c>=1: this device is the leader of its group (receives the stream and relays it).</summary>
    public bool IsGroupLeader => Txt.TryGetValue("igl", out var v) && v == "1";
    /// <summary>TXT <c>gcgl</c>=1: the group this device advertises contains its leader.</summary>
    public bool GroupContainsLeader => Txt.TryGetValue("gcgl", out var v) && v == "1";
    public string? SourceVersion { get; init; }
    public string? OsVersion { get; init; }
    /// <summary>Access control level (TXT <c>acl</c>); 0 = everyone.</summary>
    public int? AccessControl { get; init; }

    /// <summary>Preferred address: IPv4 first, then IPv6.</summary>
    public IPAddress? PreferredAddress => IPv4Addresses.FirstOrDefault() ?? IPv6Addresses.FirstOrDefault();

    public bool HasFeature(int bit) => bit is >= 0 and < 64 && (Features & (1UL << bit)) != 0;
    public bool HasFlag(long mask) => (Flags & mask) != 0;

    public bool SupportsAudio => HasFeature(AirPlayFeatureBits.Audio);
    public bool SupportsBufferedAudio => HasFeature(AirPlayFeatureBits.BufferedAudio);
    public bool SupportsPtp => HasFeature(AirPlayFeatureBits.Ptp);
    public bool SupportsTransientPairing => HasFeature(AirPlayFeatureBits.TransientPairing);
    public bool SupportsHomeKitPairing => HasFeature(AirPlayFeatureBits.HomeKitPairingAndAccessControl);
    public bool SupportsSystemPairing => HasFeature(AirPlayFeatureBits.SystemPairing);

    public bool RequiresPin => HasFlag(AirPlayStatusFlags.PinRequired);
    public bool RequiresPassword => HasFlag(AirPlayStatusFlags.PasswordRequired);
    public bool RequiresOneTimePairing => HasFlag(AirPlayStatusFlags.OneTimePairingRequired);
    /// <summary>Restricted to a home/admins (acl greater than 0).</summary>
    public bool HasAccessControl => AccessControl is > 0;

    /// <summary>Audio receiver speaking AirPlay 2 (buffered audio and/or PTP, not just legacy streaming).</summary>
    public bool IsAirPlay2Audio => SupportsAudio && (SupportsBufferedAudio || SupportsPtp);

    /// <summary>True when Kolonka can plausibly stream without any user interaction.</summary>
    public bool CanStreamWithoutInteraction =>
        IsAirPlay2Audio && SupportsTransientPairing && !RequiresPin && !RequiresPassword && !HasAccessControl;

    /// <summary>Builds a device from the TXT dictionary. Unknown/malformed fields are left at defaults.</summary>
    public static AirPlayDevice FromTxt(
        string name, string? hostName, int port,
        IEnumerable<IPAddress> addresses, IReadOnlyDictionary<string, string> txt)
    {
        var t = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in txt) t[kv.Key.ToLowerInvariant()] = kv.Value;

        string? Get(params string[] keys)
        {
            foreach (var k in keys) if (t.TryGetValue(k, out var v) && v.Length > 0) return v;
            return null;
        }

        AirPlayTxtParser.TryParseFeatures(Get("features", "ft"), out var features);
        AirPlayTxtParser.TryParseFlags(Get("flags", "sf"), out var flags);
        int? acl = int.TryParse(Get("acl"), out var a) ? a : null;

        var list = addresses.Distinct().ToList();
        return new AirPlayDevice
        {
            Name = name,
            HostName = hostName,
            Port = port,
            IPv4Addresses = list.Where(x => x.AddressFamily == AddressFamily.InterNetwork)
                .OrderBy(x => IsLinkLocal4(x) ? 1 : 0).ToList(),
            IPv6Addresses = list.Where(x => x.AddressFamily == AddressFamily.InterNetworkV6).ToList(),
            Txt = t,
            Features = features,
            Flags = flags,
            Model = Get("model", "am"),
            DeviceId = Get("deviceid"),
            PublicKey = Get("pk"),
            PairingId = Get("pi"),
            GroupId = Get("gid"),
            SourceVersion = Get("srcvers", "vs"),
            OsVersion = Get("osvers", "ov"),
            AccessControl = acl,
        };
    }

    private static bool IsLinkLocal4(IPAddress a)
    {
        var b = a.GetAddressBytes();
        return b[0] == 169 && b[1] == 254;
    }
}
