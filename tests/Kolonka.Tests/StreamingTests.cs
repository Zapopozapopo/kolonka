using System.Buffers.Binary;
using System.Security.Cryptography;
using Kolonka.Core.Streaming;
using Xunit;

namespace Kolonka.Tests;

public class StreamingTests
{
    static readonly byte[] Key = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();

    [Fact]
    public void AudioPacket_Layout_HeaderTagAndNonce()
    {
        using var b = new AudioPacketBuilder(Key, 0xAABBCCDD);
        var payload = Enumerable.Range(0, 100).Select(i => (byte)(i * 3)).ToArray();
        var p = b.Build(0x1234, 0x01020304, payload, first: true);

        Assert.Equal(12 + 100 + 16 + 8, p.Length);
        Assert.Equal(0x80, p[0]);
        Assert.Equal(0xE0, p[1]); // marker bit set on the first packet
        Assert.Equal(0x1234, BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(2)));
        Assert.Equal(0x01020304u, BinaryPrimitives.ReadUInt32BigEndian(p.AsSpan(4)));
        Assert.Equal(0xAABBCCDDu, BinaryPrimitives.ReadUInt32BigEndian(p.AsSpan(8)));
        Assert.Equal(0UL, BinaryPrimitives.ReadUInt64LittleEndian(p.AsSpan(p.Length - 8))); // first nonce = counter 0
        Assert.Equal(payload, AudioPacketBuilder.Open(Key, p));

        var p2 = b.Build(0x1235, 0x01020304 + 352, payload, first: false);
        Assert.Equal(0x60, p2[1]);
        Assert.Equal(1UL, BinaryPrimitives.ReadUInt64LittleEndian(p2.AsSpan(p2.Length - 8))); // counter increments per packet
        Assert.NotEqual(p.AsSpan(12, 100).ToArray(), p2.AsSpan(12, 100).ToArray()); // different nonce => different ciphertext
    }

    [Fact]
    public void AudioPacket_MatchesIndependentChaChaComputation()
    {
        using var b = new AudioPacketBuilder(Key, 7);
        var payload = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9 };
        var p = b.Build(1, 2, payload, false);
        // Independent: nonce = 4 zero bytes + counter 0 as 8 LE bytes, AAD = RTP header bytes 4..11.
        var nonce = new byte[12];
        var ct = new byte[payload.Length]; var tag = new byte[16];
        using var c = new ChaCha20Poly1305(Key);
        c.Encrypt(nonce, payload, ct, tag, p.AsSpan(4, 8));
        Assert.Equal(ct, p.AsSpan(12, payload.Length).ToArray());
        Assert.Equal(tag, p.AsSpan(12 + payload.Length, 16).ToArray());
    }

    [Fact]
    public void AudioPacket_TamperedHeaderFailsAuthentication()
    {
        using var b = new AudioPacketBuilder(Key, 7);
        var p = b.Build(1, 2, new byte[50], false);
        p[5] ^= 1; // timestamp is part of the AAD
        Assert.ThrowsAny<CryptographicException>(() => AudioPacketBuilder.Open(Key, p));
        p[5] ^= 1; p[20] ^= 1; // ciphertext
        Assert.ThrowsAny<CryptographicException>(() => AudioPacketBuilder.Open(Key, p));
    }

    [Fact]
    public void TimingPacket_EncodeDecodeRoundTrip_AndReplySemantics()
    {
        var req = new TimingPacket(0x80, TimingPacket.TypeRequest, 7, 0, 0, 0x0123456789ABCDEFUL);
        var wire = req.Encode();
        Assert.Equal(32, wire.Length);
        Assert.Equal(0xD2, wire[1]);
        Assert.True(TimingPacket.TryDecode(wire, out var back));
        Assert.Equal(req, back);
        Assert.Equal(0x0123456789ABCDEFUL, BinaryPrimitives.ReadUInt64BigEndian(wire.AsSpan(24)));

        var reply = TimingPacket.Reply(back, 0x1111222233334444UL);
        Assert.Equal(TimingPacket.TypeReply, reply.Type);
        Assert.Equal(req.Sent, reply.Reference);      // origin timestamp echoed
        Assert.Equal(0x1111222233334444UL, reply.Received);
        Assert.Equal(0x1111222233334444UL, reply.Sent);
        Assert.False(TimingPacket.TryDecode(new byte[10], out _));
    }

    [Fact]
    public void Ntp_Conversion()
    {
        // Unix epoch is 2208988800 s after the NTP epoch; half a second is 0x80000000 in the fraction.
        var ntp = Ntp.FromUnixTicks100ns(5_000_000);
        Assert.Equal(2208988800UL, ntp >> 32);
        Assert.Equal(0x80000000UL, ntp & 0xFFFFFFFF);
        Assert.Equal(2208988800.5, Ntp.ToSeconds(ntp), 6);
        Assert.Equal(2208988802.0, Ntp.ToSeconds(Ntp.AddSeconds(ntp, 1.5)), 6);
    }

    [Fact]
    public void SyncPacket_Layout()
    {
        var s = ControlPackets.EncodeSync(true, 1000, 0x0000000100000002UL, 1000 + 88200);
        Assert.Equal(20, s.Length);
        Assert.Equal(0x90, s[0]); Assert.Equal(0xD4, s[1]);
        Assert.Equal(1000u, BinaryPrimitives.ReadUInt32BigEndian(s.AsSpan(4)));
        Assert.Equal(0x0000000100000002UL, BinaryPrimitives.ReadUInt64BigEndian(s.AsSpan(8)));
        Assert.Equal(89200u, BinaryPrimitives.ReadUInt32BigEndian(s.AsSpan(16)));
        Assert.Equal(0x80, ControlPackets.EncodeSync(false, 0, 0, 0)[0]);
    }

    [Fact]
    public void Retransmit_RequestAndResponse()
    {
        var req = ControlPackets.EncodeRetransmitRequest(65534, 3);
        Assert.True(ControlPackets.TryDecodeRetransmitRequest(req, out var seq, out var n));
        Assert.Equal(65534, seq); Assert.Equal(3, n);

        using var b = new AudioPacketBuilder(Key, 1);
        var orig = b.Build(0xFFFE, 5, new byte[20], false);
        var resp = ControlPackets.EncodeRetransmitResponse(orig);
        Assert.Equal(0xD6, resp[1]);
        Assert.Equal(0xFFFE, BinaryPrimitives.ReadUInt16BigEndian(resp.AsSpan(2)));
        Assert.Equal(orig, resp.AsSpan(4).ToArray());
        Assert.False(ControlPackets.TryDecodeRetransmitRequest(new byte[] { 0x80, 0xD4, 0, 0, 0, 0, 0, 0 }, out _, out _));
    }

    [Theory]
    [InlineData(1.0, 0.0)]
    [InlineData(0.5, -15.0)]
    [InlineData(0.0, -144.0)]
    public void VolumeMapping(double linear, double db) => Assert.Equal(db, AirPlay2Streamer.VolumeToDb(linear), 6);
}

public class TimelineTests
{
    [Fact]
    public void Resync_LeavesOnTimeAndAheadAlone_AndSkipsAfterGap()
    {
        ulong a = Ntp.FromUnixTicks100ns(0);
        ulong later(double s) => Ntp.AddSeconds(a, s);
        uint anchor = 4_000_000_000; // near wrap
        // on time (next = anchor + 2s of samples at t=2s)
        Assert.Equal(anchor + 88200, Timeline.Resync(anchor, a, later(2), anchor + 88200, 44100, 11025));
        // slightly behind (100 ms) -> untouched
        Assert.Equal(anchor + 83790, Timeline.Resync(anchor, a, later(2), anchor + 83790, 44100, 11025));
        // ahead (burst) -> untouched
        Assert.Equal(anchor + 100000, Timeline.Resync(anchor, a, later(2), anchor + 100000, 44100, 11025));
        // 3 s gap -> jumps to wall clock, with uint wrap-around handled
        Assert.Equal(unchecked(anchor + 44100 * 5), Timeline.Resync(anchor, a, later(5), anchor + 88200, 44100, 11025));
    }
}
