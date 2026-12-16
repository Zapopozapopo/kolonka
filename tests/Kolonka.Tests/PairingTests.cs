using System.Security.Cryptography;
using Kolonka.Core.Pairing;
using Kolonka.Core.Protocol;

namespace Kolonka.Tests;

public class Tlv8Tests
{
    [Fact]
    public void RoundTripsSimple()
    {
        var enc = Tlv8.Encode((TlvType.State, new byte[] { 1 }), (TlvType.Method, new byte[] { 0 }), (TlvType.Flags, new byte[] { 0x10 }));
        Assert.Equal(new byte[] { 6, 1, 1, 0, 1, 0, 0x13, 1, 0x10 }, enc);
        var d = Tlv8.Decode(enc);
        Assert.Equal(new byte[] { 1 }, d[TlvType.State]);
        Assert.Equal(new byte[] { 0x10 }, d[TlvType.Flags]);
    }

    [Theory]
    [InlineData(254)] [InlineData(255)] [InlineData(256)] [InlineData(384)] [InlineData(510)] [InlineData(700)]
    public void FragmentsLongValues(int len)
    {
        var v = RandomNumberGenerator.GetBytes(len);
        var enc = Tlv8.Encode((TlvType.PublicKey, v), (TlvType.State, new byte[] { 3 }));
        var d = Tlv8.Decode(enc);
        Assert.Equal(v, d[TlvType.PublicKey]);
        Assert.Equal(new byte[] { 3 }, d[TlvType.State]);
    }

    [Fact]
    public void SameTypeAdjacentItemsGetSeparator()
    {
        var items = new[] { new KeyValuePair<byte, byte[]>(1, new byte[] { 1 }), new KeyValuePair<byte, byte[]>(1, new byte[] { 2 }) };
        var list = Tlv8.DecodeList(Tlv8.Encode(items)).Where(k => k.Key == 1).ToList();
        Assert.Equal(2, list.Count);
    }

    [Fact]
    public void RejectsTruncated() => Assert.Throws<FormatException>(() => Tlv8.Decode(new byte[] { 1, 5, 1 }));
}

public class CryptoTests
{
    [Fact]
    public void FramingRoundTripsAcrossFrameBoundaries()
    {
        var k1 = RandomNumberGenerator.GetBytes(32);
        var k2 = RandomNumberGenerator.GetBytes(32);
        var wire = new MemoryStream();
        var payload = RandomNumberGenerator.GetBytes(3000);
        var w = new HapEncryptedStream(wire, k1, k2);
        w.Write(payload, 0, 2500);
        w.Write(payload, 2500, 500);
        var bytes = wire.ToArray();
        Assert.Equal(1024, BitConverter.ToUInt16(bytes, 0));
        Assert.Equal(3000 + 4 * (2 + 16), bytes.Length); // 1024+1024+452, then 500
        var rd = new HapEncryptedStream(new MemoryStream(bytes), k2, k1);
        var got = new byte[3000];
        int n = 0;
        while (n < 3000) { int r = rd.Read(got, n, 3000 - n); Assert.True(r > 0); n += r; }
        Assert.Equal(payload, got);
    }

    [Fact]
    public void TamperedFrameFails()
    {
        var k = RandomNumberGenerator.GetBytes(32);
        var wire = new MemoryStream();
        new HapEncryptedStream(wire, k, k).Write(new byte[] { 1, 2, 3 }, 0, 3);
        var bytes = wire.ToArray();
        bytes[3] ^= 1;
        var rd = new HapEncryptedStream(new MemoryStream(bytes), k, k);
        Assert.ThrowsAny<CryptographicException>(() => rd.Read(new byte[3], 0, 3));
    }

    [Fact]
    public void FrameLayoutIsLengthCiphertextTag()
    {
        var key = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        var wire = new MemoryStream();
        new HapEncryptedStream(wire, key, key).Write(new byte[] { 9, 8, 7 }, 0, 3);
        var f = wire.ToArray();
        Assert.Equal(2 + 3 + 16, f.Length);
        Assert.Equal(new byte[] { 3, 0 }, f[..2]);
        var plain = HapCrypto.Open(key, new byte[12], f[2..], new byte[] { 3, 0 }); // first frame uses counter 0
        Assert.Equal(new byte[] { 9, 8, 7 }, plain);
    }

    [Fact]
    public void KeyDerivationMatchesManualHkdf()
    {
        var secret = Enumerable.Range(0, 64).Select(i => (byte)(i * 3)).ToArray();
        var a = HapSessionKeys.Derive(secret);
        Assert.NotEqual(a.ClientToDeviceKey, a.DeviceToClientKey);
        var prk = HMACSHA512.HashData("Control-Salt"u8.ToArray(), secret);
        var info = "Control-Write-Encryption-Key"u8.ToArray().Concat(new byte[] { 1 }).ToArray();
        Assert.Equal(HMACSHA512.HashData(prk, info)[..32], a.ClientToDeviceKey);
    }
}

public class SrpTests
{
    [Fact]
    public void GroupIs3072BitWithGenerator5()
    {
        Assert.Equal(3072, (int)SrpParams.N.GetBitLength());
        Assert.Equal(5, (int)SrpParams.G);
    }

    [Fact]
    public void ClientAndServerAgree()
    {
        for (int i = 0; i < 3; i++)
        {
            var server = new SrpServer("Pair-Setup", "3939");
            var client = new SrpClient("Pair-Setup", "3939");
            var m1 = client.ComputeProof(server.Salt, server.PublicKey);
            var m2 = server.Verify(client.PublicKey, m1);
            Assert.NotNull(m2);
            Assert.True(client.VerifyServerProof(m2!));
            Assert.Equal(server.SessionKey, client.SessionKey);
            Assert.Equal(64, client.SessionKey!.Length);
        }
    }

    [Fact]
    public void WrongPinFails()
    {
        var server = new SrpServer("Pair-Setup", "3939");
        var client = new SrpClient("Pair-Setup", "0000");
        var m1 = client.ComputeProof(server.Salt, server.PublicKey);
        Assert.Null(server.Verify(client.PublicKey, m1));
    }

    [Fact]
    public void RejectsZeroServerKey() =>
        Assert.Throws<CryptographicException>(() => new SrpClient("u", "p").ComputeProof(new byte[16], new byte[384]));
}

public class PlistTests
{
    static Dictionary<string, object?> InfoFixture() => new()
    {
        ["model"] = "AudioAccessory0,0", ["name"] = "Test Speaker", ["deviceID"] = "00:00:00:00:00:00",
        ["features"] = 4338492358388599296L, ["statusFlags"] = 525316L, ["protocolVersion"] = "1.1",
        ["pk"] = new byte[32], ["canRecordScreenStream"] = false, ["hasUDPMirroringSupport"] = true,
        ["initialVolume"] = -16.875,
        ["audioFormats"] = new List<object?> { new Dictionary<string, object?> { ["type"] = 100L, ["audioInputFormats"] = 67108860L } },
        ["displays"] = Enumerable.Range(0, 40).Select(i => (object?)(long)i).ToList(),
        ["supportedFormats"] = new Dictionary<string, object?> { ["audioStream"] = 21235712L, ["bufferStream"] = -577021992844656640L },
        ["unicode"] = "Кухня",
    };

    [Fact]
    public void InfoFixtureRoundTrips()
    {
        var bin = Plist.Write(InfoFixture());
        var d = Assert.IsType<Dictionary<string, object?>>(Plist.Parse(bin));
        Assert.Equal("AudioAccessory0,0", d["model"]);
        Assert.Equal(4338492358388599296L, d["features"]);
        Assert.Equal(-16.875, d["initialVolume"]);
        Assert.Equal(false, d["canRecordScreenStream"]);
        Assert.Equal(32, ((byte[])d["pk"]!).Length);
        Assert.Equal(40, ((List<object?>)d["displays"]!).Count);
        Assert.Equal("Кухня", d["unicode"]);
        var fmt = (Dictionary<string, object?>)d["supportedFormats"]!;
        Assert.Equal(-577021992844656640L, fmt["bufferStream"]);
        var af = (List<object?>)d["audioFormats"]!;
        Assert.Equal(100L, ((Dictionary<string, object?>)af[0]!)["type"]);
    }

    [Fact]
    public void ParsesHandBuiltBplist()
    {
        // {"a": 1}: objects at 8 (dict), 11 (string), 13 (int); offset table at 15
        byte[] b = [.. "bplist00"u8.ToArray(), 0xD1, 0x01, 0x02, 0x51, (byte)'a', 0x10, 0x01,
            8, 11, 13,
            0, 0, 0, 0, 0, 0, 1, 1,
            0, 0, 0, 0, 0, 0, 0, 3,
            0, 0, 0, 0, 0, 0, 0, 0,
            0, 0, 0, 0, 0, 0, 0, 15];
        var d = Assert.IsType<Dictionary<string, object?>>(Plist.Parse(b));
        Assert.Equal(1L, d["a"]);
    }

    [Fact]
    public void RejectsGarbage() => Assert.Throws<FormatException>(() => Plist.Parse(new byte[50]));
}
