using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Agreement.Srp;

namespace Kolonka.Core.Pairing;

/// <summary>
/// SRP-6a as used by HomeKit pairing: 3072-bit group (RFC 5054, g=5), SHA-512, user "Pair-Setup".
/// Written from the HAP/RFC 5054 descriptions; the group constants come from BouncyCastle.
/// </summary>
public static class SrpParams
{
    public static readonly BigInteger N;
    public static readonly BigInteger G;
    public static readonly int Len = 384;

    static SrpParams()
    {
        var grp = Srp6StandardGroups.rfc5054_3072;
        N = ToBig(grp.N.ToByteArrayUnsigned());
        G = ToBig(grp.G.ToByteArrayUnsigned());
    }

    internal static BigInteger ToBig(byte[] be) => new(be, isUnsigned: true, isBigEndian: true);
    internal static byte[] ToBytes(BigInteger v) => v.ToByteArray(isUnsigned: true, isBigEndian: true);
    internal static byte[] Pad(BigInteger v)
    {
        var b = ToBytes(v);
        if (b.Length >= Len) return b;
        var r = new byte[Len];
        b.CopyTo(r, Len - b.Length);
        return r;
    }
    internal static byte[] H(params byte[][] parts)
    {
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        foreach (var p in parts) h.AppendData(p);
        return h.GetHashAndReset();
    }
    internal static BigInteger K => ToBig(H(ToBytes(N), Pad(G)));
    internal static BigInteger X(byte[] user, byte[] pass, byte[] salt) =>
        ToBig(H(salt, H(user, ":"u8.ToArray(), pass)));
}

public sealed class SrpClient
{
    readonly byte[] _user, _pass;
    readonly BigInteger _a, _A;
    public byte[] PublicKey => SrpParams.Pad(_A);
    public byte[]? SessionKey { get; private set; }
    byte[]? _m1, _m2;

    public SrpClient(string user, string password, byte[]? privateKey = null)
    {
        _user = Encoding.UTF8.GetBytes(user);
        _pass = Encoding.UTF8.GetBytes(password);
        var raw = privateKey ?? RandomNumberGenerator.GetBytes(32);
        _a = SrpParams.ToBig(raw);
        _A = BigInteger.ModPow(SrpParams.G, _a, SrpParams.N);
    }

    /// <summary>Process server salt + public key B; returns client proof M1.</summary>
    public byte[] ComputeProof(byte[] salt, byte[] serverPublic)
    {
        var N = SrpParams.N; var g = SrpParams.G;
        var B = SrpParams.ToBig(serverPublic);
        if (B % N == 0) throw new CryptographicException("SRP: invalid server public key");
        var u = SrpParams.ToBig(SrpParams.H(SrpParams.Pad(_A), SrpParams.Pad(B)));
        var x = SrpParams.X(_user, _pass, salt);
        var k = SrpParams.K;
        var gx = BigInteger.ModPow(g, x, N);
        var diff = ((B - k * gx) % N + N) % N;
        var S = BigInteger.ModPow(diff, _a + u * x, N);
        SessionKey = SrpParams.H(SrpParams.ToBytes(S));
        var hn = SrpParams.H(SrpParams.ToBytes(N));
        var hg = SrpParams.H(SrpParams.ToBytes(g));
        for (int i = 0; i < hn.Length; i++) hn[i] ^= hg[i];
        _m1 = SrpParams.H(hn, SrpParams.H(_user), salt, SrpParams.ToBytes(_A), SrpParams.ToBytes(B), SessionKey);
        _m2 = SrpParams.H(SrpParams.ToBytes(_A), _m1, SessionKey);
        return _m1;
    }

    public bool VerifyServerProof(byte[] m2) =>
        _m2 != null && CryptographicOperations.FixedTimeEquals(_m2, m2);
}

/// <summary>Server half, used for self-consistency tests (and could back a software receiver).</summary>
public sealed class SrpServer
{
    readonly byte[] _user;
    readonly BigInteger _v, _b, _B;
    readonly byte[] _salt;
    public byte[] Salt => _salt;
    public byte[] PublicKey => SrpParams.Pad(_B);
    public byte[]? SessionKey { get; private set; }
    public byte[]? ServerProof { get; private set; }

    public SrpServer(string user, string password, byte[]? salt = null, byte[]? privateKey = null)
    {
        _user = Encoding.UTF8.GetBytes(user);
        _salt = salt ?? RandomNumberGenerator.GetBytes(16);
        var x = SrpParams.X(_user, Encoding.UTF8.GetBytes(password), _salt);
        _v = BigInteger.ModPow(SrpParams.G, x, SrpParams.N);
        _b = SrpParams.ToBig(privateKey ?? RandomNumberGenerator.GetBytes(32));
        _B = (SrpParams.K * _v + BigInteger.ModPow(SrpParams.G, _b, SrpParams.N)) % SrpParams.N;
    }

    /// <summary>Verify client proof; returns server proof M2 or null on mismatch.</summary>
    public byte[]? Verify(byte[] clientPublic, byte[] m1)
    {
        var N = SrpParams.N;
        var A = SrpParams.ToBig(clientPublic);
        if (A % N == 0) return null;
        var u = SrpParams.ToBig(SrpParams.H(SrpParams.Pad(A), SrpParams.Pad(_B)));
        var S = BigInteger.ModPow(A * BigInteger.ModPow(_v, u, N) % N, _b, N);
        SessionKey = SrpParams.H(SrpParams.ToBytes(S));
        var hn = SrpParams.H(SrpParams.ToBytes(N));
        var hg = SrpParams.H(SrpParams.ToBytes(SrpParams.G));
        for (int i = 0; i < hn.Length; i++) hn[i] ^= hg[i];
        var expect = SrpParams.H(hn, SrpParams.H(_user), _salt, SrpParams.ToBytes(A), SrpParams.ToBytes(_B), SessionKey);
        if (!CryptographicOperations.FixedTimeEquals(expect, m1)) return null;
        ServerProof = SrpParams.H(SrpParams.ToBytes(A), expect, SessionKey);
        return ServerProof;
    }
}
