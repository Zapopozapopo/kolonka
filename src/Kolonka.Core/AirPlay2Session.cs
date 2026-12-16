using Kolonka.Core.Discovery;
using Kolonka.Core.Net;
using Kolonka.Core.Pairing;
using Kolonka.Core.Protocol;

namespace Kolonka.Core;

/// <summary>An authenticated AirPlay 2 control connection (TCP 7000) with the encrypted channel switched on.</summary>
public sealed class AirPlay2Session : IDisposable
{
    public RtspConnection Connection { get; }
    public HapSessionKeys Keys { get; }
    /// <summary>Decoded GET /info reply (plain dictionary), as received before pairing.</summary>
    public Dictionary<string, object?> Info { get; }
    public AirPlayDevice Device { get; }

    AirPlay2Session(RtspConnection c, HapSessionKeys k, Dictionary<string, object?> info, AirPlayDevice d)
    { Connection = c; Keys = k; Info = info; Device = d; }

    /// <summary>
    /// Connects, reads /info, runs transient pair-setup, switches to the encrypted channel and proves it works
    /// with an encrypted request.
    /// </summary>
    public static async Task<AirPlay2Session> ConnectAsync(AirPlayDevice device, Action<string>? log = null, CancellationToken ct = default)
    {
        var addr = device.PreferredAddress ?? throw new InvalidOperationException("Device has no address");
        var conn = await RtspConnection.ConnectAsync(addr, device.Port, ct).ConfigureAwait(false);
        conn.Log = log;
        try
        {
            var info = await GetInfoAsync(conn, ct).ConfigureAwait(false);
            var keys = await HapPairing.TransientSetupAsync(conn, HapPairing.TransientPin, log, ct).ConfigureAwait(false);
            conn.EnableEncryption(keys.ClientToDeviceKey, keys.DeviceToClientKey);
            // Prove the channel: an authenticated, encrypted request must get a decryptable answer.
            var check = await conn.SendAsync("GET", "/info", ct: ct).ConfigureAwait(false);
            if (!check.IsOk) throw new PairingException($"Encrypted GET /info failed: {check.Status} {check.Reason}");
            return new AirPlay2Session(conn, keys, info, device);
        }
        catch { conn.Dispose(); throw; }
    }

    public static async Task<Dictionary<string, object?>> GetInfoAsync(RtspConnection conn, CancellationToken ct = default)
    {
        var r = await conn.SendAsync("GET", "/info", ct: ct).ConfigureAwait(false);
        if (!r.IsOk) throw new RtspException($"GET /info failed: {r.Status} {r.Reason}", r);
        return Plist.Parse(r.Body) as Dictionary<string, object?> ?? throw new RtspException("/info did not return a dictionary", r);
    }

    public void Dispose() => Connection.Dispose();
}
