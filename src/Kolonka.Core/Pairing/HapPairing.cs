using System.Security.Cryptography;
using System.Text;
using Kolonka.Core.Net;
using Kolonka.Core.Protocol;
using Org.BouncyCastle.Crypto.Agreement;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;

namespace Kolonka.Core.Pairing;

public sealed class PairingException(string message, int? hapError = null) : Exception(message)
{
    public int? HapError { get; } = hapError;
}

/// <summary>Keys for the encrypted control channel plus the shared secret later stream keys derive from.</summary>
public sealed record HapSessionKeys(byte[] SharedSecret, byte[] ClientToDeviceKey, byte[] DeviceToClientKey)
{
    public static HapSessionKeys Derive(byte[] sharedSecret) => new(
        sharedSecret,
        HapCrypto.Hkdf(sharedSecret, "Control-Salt", "Control-Write-Encryption-Key"),
        HapCrypto.Hkdf(sharedSecret, "Control-Salt", "Control-Read-Encryption-Key"));
}

/// <summary>Long-term identity for non-transient pairing (design only; storage via DPAPI is a later phase).</summary>
public sealed record PairingCredentials(string ClientId, byte[] ClientPrivateKey, byte[] DevicePublicKey);

public static class HapPairing
{
    const string ContentType = "application/octet-stream";
    public const string TransientPin = "3939";

    static async Task<Dictionary<byte, byte[]>> ExchangeAsync(RtspConnection c, string uri, byte[] tlv, string step, CancellationToken ct)
    {
        var resp = await c.SendAsync("POST", uri, tlv, ContentType,
            new Dictionary<string, string> { ["X-Apple-HKP"] = "4" }, ct).ConfigureAwait(false);
        Dictionary<byte, byte[]> reply = new();
        if (resp.Body.Length > 0)
        {
            try { reply = Tlv8.Decode(resp.Body); } catch (FormatException) { }
        }
        if (reply.TryGetValue(TlvType.Error, out var err))
        {
            int code = err.Length > 0 ? err[0] : -1;
            throw new PairingException($"{step}: receiver reported HAP error {code} ({ErrorName(code)})", code);
        }
        if (!resp.IsOk)
            throw new PairingException($"{step}: HTTP/RTSP status {resp.Status} {resp.Reason} (body {resp.Body.Length} bytes)");
        return reply;
    }

    static string ErrorName(int c) => c switch
    {
        1 => "Unknown", 2 => "Authentication", 3 => "Backoff", 4 => "MaxPeers", 5 => "MaxTries", 6 => "Unavailable", 7 => "Busy", _ => "?"
    };

    static byte[] Req(Dictionary<byte, byte[]> d, byte t, string step) =>
        d.TryGetValue(t, out var v) ? v : throw new PairingException($"{step}: reply lacks TLV 0x{t:X2}");

    /// <summary>Transient pair-setup (M1..M4, no long-term keys). Returns keys for the encrypted channel.</summary>
    public static async Task<HapSessionKeys> TransientSetupAsync(RtspConnection c, string pin = TransientPin,
        Action<string>? log = null, CancellationToken ct = default)
    {
        // M1: state 1, method 0, flags 0x10 (transient)
        var m2 = await ExchangeAsync(c, "/pair-setup", Tlv8.Encode(
            (TlvType.State, new byte[] { 1 }), (TlvType.Method, new byte[] { 0 }), (TlvType.Flags, new byte[] { 0x10 })),
            "pair-setup M1", ct).ConfigureAwait(false);
        log?.Invoke($"pair-setup M2 TLVs: {string.Join(",", m2.Keys.Select(k => $"0x{k:X2}({m2[k].Length})"))}");
        var salt = Req(m2, TlvType.Salt, "pair-setup M2");
        var serverPub = Req(m2, TlvType.PublicKey, "pair-setup M2");

        var srp = new SrpClient("Pair-Setup", pin);
        var m1proof = srp.ComputeProof(salt, serverPub);

        // M3: A + proof
        var m4 = await ExchangeAsync(c, "/pair-setup", Tlv8.Encode(
            (TlvType.State, new byte[] { 3 }), (TlvType.PublicKey, srp.PublicKey), (TlvType.Proof, m1proof)),
            "pair-setup M3", ct).ConfigureAwait(false);
        log?.Invoke($"pair-setup M4 TLVs: {string.Join(",", m4.Keys.Select(k => $"0x{k:X2}({m4[k].Length})"))}");
        var serverProof = Req(m4, TlvType.Proof, "pair-setup M4");
        if (!srp.VerifyServerProof(serverProof))
            throw new PairingException("pair-setup M4: server proof mismatch (wrong PIN or SRP incompatibility)");
        return HapSessionKeys.Derive(srp.SessionKey!);
    }

    /// <summary>
    /// Pair-verify with stored long-term credentials (HAP). Not usable for transient pairing, which has no long-term keys.
    /// Returns keys derived from the X25519 shared secret.
    /// </summary>
    public static async Task<HapSessionKeys> VerifyAsync(RtspConnection c, PairingCredentials creds,
        Action<string>? log = null, CancellationToken ct = default)
    {
        var rng = new SecureRandom();
        var priv = new X25519PrivateKeyParameters(rng);
        var pub = priv.GeneratePublicKey().GetEncoded();

        var m2 = await ExchangeAsync(c, "/pair-verify", Tlv8.Encode(
            (TlvType.State, new byte[] { 1 }), (TlvType.PublicKey, pub)), "pair-verify M1", ct).ConfigureAwait(false);
        var devPub = Req(m2, TlvType.PublicKey, "pair-verify M2");
        var enc = Req(m2, TlvType.EncryptedData, "pair-verify M2");

        var shared = new byte[32];
        priv.GenerateSecret(new X25519PublicKeyParameters(devPub, 0), shared, 0);
        var verifyKey = HapCrypto.Hkdf(shared, "Pair-Verify-Encrypt-Salt", "Pair-Verify-Encrypt-Info");
        var sub = Tlv8.Decode(HapCrypto.Open(verifyKey, HapCrypto.TextNonce("PV-Msg02"), enc));
        var devId = Req(sub, TlvType.Identifier, "pair-verify M2 sub");
        var devSig = Req(sub, TlvType.Signature, "pair-verify M2 sub");

        var verifier = new Ed25519Signer();
        verifier.Init(false, new Ed25519PublicKeyParameters(creds.DevicePublicKey, 0));
        var info = devPub.Concat(devId).Concat(pub).ToArray();
        verifier.BlockUpdate(info, 0, info.Length);
        if (!verifier.VerifySignature(devSig)) throw new PairingException("pair-verify: device signature invalid");

        var signer = new Ed25519Signer();
        signer.Init(true, new Ed25519PrivateKeyParameters(creds.ClientPrivateKey, 0));
        var myId = Encoding.UTF8.GetBytes(creds.ClientId);
        var myInfo = pub.Concat(myId).Concat(devPub).ToArray();
        signer.BlockUpdate(myInfo, 0, myInfo.Length);
        var sig = signer.GenerateSignature();
        var subOut = Tlv8.Encode((TlvType.Identifier, myId), (TlvType.Signature, sig));
        var encOut = HapCrypto.Seal(verifyKey, HapCrypto.TextNonce("PV-Msg03"), subOut);
        await ExchangeAsync(c, "/pair-verify", Tlv8.Encode(
            (TlvType.State, new byte[] { 3 }), (TlvType.EncryptedData, encOut)), "pair-verify M3", ct).ConfigureAwait(false);
        log?.Invoke("pair-verify OK");
        return HapSessionKeys.Derive(shared);
    }
}
