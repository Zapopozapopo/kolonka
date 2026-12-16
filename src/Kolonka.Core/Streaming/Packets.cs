using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Kolonka.Core.Streaming;

/// <summary>NTP-format (seconds since 1900, 32.32 fixed point) clock helpers used by timing and sync packets.</summary>
public static class Ntp
{
    const long UnixToNtpSeconds = 2208988800L;

    public static ulong FromUnixTicks100ns(long unix100ns)
    {
        long sec = unix100ns / 10_000_000;
        long rem = unix100ns % 10_000_000;
        ulong frac = (ulong)((rem << 32) / 10_000_000);
        return ((ulong)(sec + UnixToNtpSeconds) << 32) | frac;
    }

    public static ulong Now() => FromUnixTicks100ns(DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks);

    public static double ToSeconds(ulong ntp) => (ntp >> 32) + (ntp & 0xFFFFFFFF) / 4294967296.0;

    /// <summary>Adds (possibly negative) seconds to an NTP timestamp.</summary>
    public static ulong AddSeconds(ulong ntp, double seconds) => (ulong)((long)ntp + (long)(seconds * 4294967296.0));
}

/// <summary>32-byte NTP-style timing packet (UDP). Type 0xD2 = request, 0xD3 = reply.</summary>
public readonly record struct TimingPacket(byte Proto, byte Type, ushort Seq, ulong Reference, ulong Received, ulong Sent)
{
    public const int Size = 32;
    public const byte TypeRequest = 0xD2, TypeReply = 0xD3;

    public byte[] Encode()
    {
        var b = new byte[Size];
        b[0] = Proto; b[1] = Type;
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(2), Seq);
        // bytes 4..7 are padding / zero
        BinaryPrimitives.WriteUInt64BigEndian(b.AsSpan(8), Reference);
        BinaryPrimitives.WriteUInt64BigEndian(b.AsSpan(16), Received);
        BinaryPrimitives.WriteUInt64BigEndian(b.AsSpan(24), Sent);
        return b;
    }

    public static bool TryDecode(ReadOnlySpan<byte> d, out TimingPacket p)
    {
        p = default;
        if (d.Length < Size) return false;
        p = new TimingPacket(d[0], d[1], BinaryPrimitives.ReadUInt16BigEndian(d[2..]),
            BinaryPrimitives.ReadUInt64BigEndian(d[8..]), BinaryPrimitives.ReadUInt64BigEndian(d[16..]), BinaryPrimitives.ReadUInt64BigEndian(d[24..]));
        return true;
    }

    /// <summary>Answers a request: reference = request.Sent (origin), received/sent = our clock. Seq 0 is answered as 7 (behaviour kept from the verified Phase 4 code; harmless).</summary>
    public static TimingPacket Reply(TimingPacket request, ulong now) =>
        new(request.Proto, TypeReply, request.Seq == 0 ? (ushort)7 : request.Seq, request.Sent, now, now);
}

/// <summary>Control-channel sync packet (type 0xD4, 20 bytes) and retransmit request/response helpers.</summary>
public static class ControlPackets
{
    public const int SyncSize = 20;

    /// <summary>
    /// <paramref name="rtpNowMinusLatency"/>: RTP timestamp that is being played at <paramref name="ntp"/>;
    /// <paramref name="rtpNow"/>: RTP timestamp of the audio being produced at that moment.
    /// </summary>
    public static byte[] EncodeSync(bool first, uint rtpNowMinusLatency, ulong ntp, uint rtpNow)
    {
        var b = new byte[SyncSize];
        b[0] = first ? (byte)0x90 : (byte)0x80;
        b[1] = 0xD4;
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(2), 7);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(4), rtpNowMinusLatency);
        BinaryPrimitives.WriteUInt64BigEndian(b.AsSpan(8), ntp);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(16), rtpNow);
        return b;
    }

    /// <summary>Retransmit request (payload type 0x55 with marker bit): first lost sequence number and count.</summary>
    public static bool TryDecodeRetransmitRequest(ReadOnlySpan<byte> d, out ushort lostSeq, out ushort count)
    {
        lostSeq = count = 0;
        if (d.Length < 8 || (d[1] & 0x7F) != 0x55) return false;
        lostSeq = BinaryPrimitives.ReadUInt16BigEndian(d[4..]);
        count = BinaryPrimitives.ReadUInt16BigEndian(d[6..]);
        return true;
    }

    public static byte[] EncodeRetransmitRequest(ushort lostSeq, ushort count)
    {
        var b = new byte[8];
        b[0] = 0x80; b[1] = 0xD5;
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(4), lostSeq);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(6), count);
        return b;
    }

    /// <summary>Retransmit response: 0x80 0xD6, the original sequence number, then the complete original packet.</summary>
    public static byte[] EncodeRetransmitResponse(byte[] originalPacket)
    {
        var b = new byte[4 + originalPacket.Length];
        b[0] = 0x80; b[1] = 0xD6; b[2] = originalPacket[2]; b[3] = originalPacket[3];
        originalPacket.CopyTo(b, 4);
        return b;
    }
}

/// <summary>
/// Realtime audio RTP packet (payload type 0x60) with ChaCha20-Poly1305 payload encryption:
/// 12-byte RTP header | ciphertext | 16-byte tag | 8-byte nonce. The nonce is a per-stream little-endian packet counter
/// (sent in the clear as the last 8 bytes; the 12-byte AEAD nonce is 4 zero bytes + these 8). AAD = header bytes 4..11
/// (timestamp and SSRC).
/// </summary>
public sealed class AudioPacketBuilder : IDisposable
{
    public const int HeaderSize = 12, TagSize = 16, NonceTail = 8;
    readonly ChaCha20Poly1305 _aead;
    ulong _nonceCounter;
    public uint Ssrc { get; }

    public AudioPacketBuilder(byte[] key32, uint ssrc) { _aead = new ChaCha20Poly1305(key32); Ssrc = ssrc; }

    public static int PacketSize(int payloadLength) => HeaderSize + payloadLength + TagSize + NonceTail;

    public byte[] Build(ushort seq, uint timestamp, ReadOnlySpan<byte> payload, bool first)
    {
        var p = new byte[PacketSize(payload.Length)];
        Build(seq, timestamp, payload, first, p);
        return p;
    }

    /// <summary>Allocation-free variant: builds the packet into <paramref name="p"/> (at least <see cref="PacketSize"/> bytes) and returns its length.</summary>
    public int Build(ushort seq, uint timestamp, ReadOnlySpan<byte> payload, bool first, Span<byte> p)
    {
        int total = PacketSize(payload.Length);
        if (p.Length < total) throw new ArgumentException("Destination too small.", nameof(p));
        p[0] = 0x80;
        p[1] = first ? (byte)0xE0 : (byte)0x60;
        BinaryPrimitives.WriteUInt16BigEndian(p[2..], seq);
        BinaryPrimitives.WriteUInt32BigEndian(p[4..], timestamp);
        BinaryPrimitives.WriteUInt32BigEndian(p[8..], Ssrc);
        Span<byte> nonce = stackalloc byte[12];
        BinaryPrimitives.WriteUInt64LittleEndian(nonce[4..], _nonceCounter++);
        _aead.Encrypt(nonce, payload, p.Slice(HeaderSize, payload.Length), p.Slice(HeaderSize + payload.Length, TagSize), p.Slice(4, 8));
        nonce[4..].CopyTo(p.Slice(HeaderSize + payload.Length + TagSize));
        return total;
    }

    /// <summary>Inverse of <see cref="Build"/>, used by tests (and handy for diagnostics).</summary>
    public static byte[] Open(byte[] key32, ReadOnlySpan<byte> packet)
    {
        int n = packet.Length - HeaderSize - TagSize - NonceTail;
        if (n < 0) throw new CryptographicException("Packet too short");
        Span<byte> nonce = stackalloc byte[12];
        packet[^NonceTail..].CopyTo(nonce[4..]);
        var plain = new byte[n];
        using var a = new ChaCha20Poly1305(key32);
        a.Decrypt(nonce, packet.Slice(HeaderSize, n), packet.Slice(HeaderSize + n, TagSize), plain, packet.Slice(4, 8));
        return plain;
    }

    public void Dispose() => _aead.Dispose();
}

/// <summary>RTP timeline helpers.</summary>
public static class Timeline
{
    /// <summary>
    /// If the next RTP timestamp has fallen more than <paramref name="thresholdSamples"/> behind where the wall clock says the
    /// stream should be (the caller paused or stalled), returns the wall-clock position; otherwise returns <paramref name="nextTs"/>.
    /// A caller that is ahead of the clock (bursting) is left alone.
    /// </summary>
    public static uint Resync(uint anchorTs, ulong anchorNtp, ulong nowNtp, uint nextTs, int sampleRate, int thresholdSamples)
    {
        double elapsed = Ntp.ToSeconds(nowNtp) - Ntp.ToSeconds(anchorNtp);
        uint expected = anchorTs + (uint)(long)(elapsed * sampleRate);
        int behind = unchecked((int)(expected - nextTs));
        return behind > thresholdSamples ? expected : nextTs;
    }
}
