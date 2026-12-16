using System.Globalization;

namespace Kolonka.Core.Discovery;

/// <summary>Feature bits from the AirPlay <c>features</c> TXT field (64-bit, advertised as "lo,hi" hex).</summary>
public static class AirPlayFeatureBits
{
    public const int Audio = 9;
    public const int AudioRedundant = 11;
    public const int Fps2pt5AesGcm = 14;
    public const int AudioFormat1 = 19;
    public const int AudioFormat2 = 20;
    public const int AudioFormat3 = 21;
    public const int AudioFormat4 = 22;
    public const int UnifiedMediaControl = 30;
    public const int BufferedAudio = 40;
    public const int Ptp = 41;
    public const int HomeKitPairingAndAccessControl = 46;
    public const int SystemPairing = 47;
    public const int TransientPairing = 48;
}

/// <summary>Bits of the <c>flags</c> / <c>sf</c> TXT field.</summary>
public static class AirPlayStatusFlags
{
    public const long ProblemDetected = 0x1;
    public const long NotConfigured = 0x2;
    public const long AudioCableAttached = 0x4;
    public const long PinRequired = 0x8;
    public const long PasswordRequired = 0x80;
    public const long OneTimePairingRequired = 0x200;
}

/// <summary>Parsers for AirPlay TXT numeric fields.</summary>
public static class AirPlayTxtParser
{
    /// <summary>Parses "0xLO,0xHI" (or a single hex value) into a 64-bit feature mask.</summary>
    public static bool TryParseFeatures(string? value, out ulong features)
    {
        features = 0;
        if (string.IsNullOrWhiteSpace(value)) return false;
        var parts = value.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length is < 1 or > 2) return false;
        if (!TryParseHex(parts[0], out var lo) || lo > uint.MaxValue) return false;
        ulong hi = 0;
        if (parts.Length == 2 && (!TryParseHex(parts[1], out hi) || hi > uint.MaxValue)) return false;
        features = lo | (hi << 32);
        return true;
    }

    /// <summary>Parses a hex ("0x4a0c04") or decimal flag value.</summary>
    public static bool TryParseFlags(string? value, out long flags)
    {
        flags = 0;
        if (string.IsNullOrWhiteSpace(value)) return false;
        var v = value.Trim();
        if (v.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            if (!TryParseHex(v, out var u) || u > long.MaxValue) return false;
            flags = (long)u;
            return true;
        }
        return long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out flags);
    }

    private static bool TryParseHex(string s, out ulong value)
    {
        s = s.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        return ulong.TryParse(s, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);
    }
}
