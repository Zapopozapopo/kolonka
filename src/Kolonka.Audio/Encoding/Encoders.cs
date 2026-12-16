using System.Buffers.Binary;

namespace Kolonka.Audio.Encoding;

public enum AudioCodec { Pcm, Alac, AacEld }

/// <summary>
/// Turns one 352-sample PCM frame (<see cref="AudioFormat.FrameBytes"/> bytes, 16-bit LE stereo) into the
/// bytes that go into an RTP payload (before any ChaCha20-Poly1305 encryption). Implementations are stateless
/// per frame so a real ALAC compressor or AAC-ELD encoder can replace the managed ones.
/// </summary>
public interface IAudioEncoder
{
    AudioCodec Codec { get; }
    /// <summary>Upper bound of the encoded size of one frame.</summary>
    int MaxEncodedSize { get; }
    /// <summary>Encodes one frame into <paramref name="output"/>; returns the number of bytes written.</summary>
    int Encode(ReadOnlySpan<byte> pcm, Span<byte> output);
}

public static class AudioEncoderExtensions
{
    public static byte[] Encode(this IAudioEncoder enc, AudioFrame frame)
    {
        var buf = new byte[enc.MaxEncodedSize];
        int n = enc.Encode(frame.Pcm, buf);
        return buf.AsSpan(0, n).ToArray();
    }
}

/// <summary>Raw L16 PCM in network (big-endian) byte order.</summary>
public sealed class PcmBigEndianEncoder : IAudioEncoder
{
    public AudioCodec Codec => AudioCodec.Pcm;
    public int MaxEncodedSize => AudioFormat.FrameBytes;

    public int Encode(ReadOnlySpan<byte> pcm, Span<byte> output)
    {
        if (pcm.Length != AudioFormat.FrameBytes) throw new ArgumentException("Expected one 352-sample stereo 16-bit frame.", nameof(pcm));
        for (int i = 0; i < pcm.Length; i += 2)
        {
            output[i] = pcm[i + 1];
            output[i + 1] = pcm[i];
        }
        return pcm.Length;
    }
}

/// <summary>
/// Minimal ALAC encoder that emits "verbatim" (uncompressed) stereo frames: ID_CPE element, isNotCompressed = 1,
/// 16-bit L/R pairs, ID_END. This is valid ALAC and is what a conforming decoder handles through its
/// uncompressed path. Costs 1412 bytes per 1408 bytes of PCM (no compression, +4 bytes).
/// </summary>
public sealed class AlacVerbatimEncoder : IAudioEncoder
{
    // Bit layout of the frame (MSB first):
    //   3 bits  element tag      = 1 (ID_CPE, channel pair)
    //   4 bits  instance tag     = 0
    //  12 bits  unused           = 0
    //   1 bit   hasSize          = 0 (frame length is the 352 from the magic cookie)
    //   2 bits  bytes shifted    = 0
    //   1 bit   isNotCompressed  = 1
    //   N x (16-bit L, 16-bit R) big-endian bit order
    //   3 bits  ID_END           = 7, then zero padding to a byte boundary
    public AudioCodec Codec => AudioCodec.Alac;
    public int MaxEncodedSize => (23 + AudioFormat.FrameSamples * 32 + 3 + 7) / 8; // 1412

    public int Encode(ReadOnlySpan<byte> pcm, Span<byte> output)
    {
        if (pcm.Length != AudioFormat.FrameBytes) throw new ArgumentException("Expected one 352-sample stereo 16-bit frame.", nameof(pcm));
        if (output.Length < 1412) throw new ArgumentException("Output buffer too small.", nameof(output));
        // Fast path. The 23 header bits leave the sample data one bit off byte alignment, so every output byte is
        // the previous data byte's low 7 bits... shifted: out[3+i] = (D[i] << 1) | (D[i+1] >> 7), where D is the PCM
        // as big-endian 16-bit words (D[2k] = high byte = pcm[2k+1], D[2k+1] = low byte = pcm[2k]).
        // Header bits 001 0000 0000 0000 0000 0000 0 00 1: byte0 = 0x20, byte1 = 0, byte2 = 0000001 + first data bit.
        const int n = AudioFormat.FrameBytes; // 1408 data bytes
        output[0] = 0x20;
        output[1] = 0;
        output[2] = (byte)(0x02 | (pcm[1] >> 7)); // bit 22 = isNotCompressed
        for (int i = 0; i < n - 1; i += 2)
        {
            byte hi = pcm[i + 1], lo = pcm[i], nextHi = i + 3 < n ? pcm[i + 3] : (byte)0;
            output[3 + i] = (byte)((hi << 1) | (lo >> 7));
            output[4 + i] = (byte)((lo << 1) | (nextHi >> 7));
        }
        // The last data byte is D[1407] = pcm[1406]; its shifted byte also carries the first ID_END bit, then '11' + padding.
        output[3 + n - 1] = (byte)((pcm[n - 2] << 1) | 1);
        output[3 + n] = 0xC0;
        return 4 + n;
    }

    /// <summary>The original bit-by-bit implementation, kept as the reference the fast path is tested against.</summary>
    public int EncodeReference(ReadOnlySpan<byte> pcm, Span<byte> output)
    {
        if (pcm.Length != AudioFormat.FrameBytes) throw new ArgumentException("Expected one 352-sample stereo 16-bit frame.", nameof(pcm));
        var w = new BitWriter(output);
        w.Write(1, 3);
        w.Write(0, 4);
        w.Write(0, 12);
        w.Write(0, 1);
        w.Write(0, 2);
        w.Write(1, 1);
        for (int i = 0; i < pcm.Length; i += 2)
            w.Write((uint)(ushort)BinaryPrimitives.ReadInt16LittleEndian(pcm.Slice(i, 2)), 16);
        w.Write(7, 3);
        return w.Finish();
    }

    /// <summary>
    /// The 24-byte ALAC "magic cookie" (ALACSpecificConfig) matching this stream: frameLength 352, 16-bit,
    /// pb 40 / mb 10 / kb 14, 2 channels, maxRun 255, 44100 Hz. Needed by receivers / SDP-like setup (phase 4).
    /// </summary>
    public static byte[] MagicCookie()
    {
        var c = new byte[24];
        BinaryPrimitives.WriteUInt32BigEndian(c.AsSpan(0), AudioFormat.FrameSamples);
        c[4] = 0;   // compatibleVersion
        c[5] = 16;  // bitDepth
        c[6] = 40;  // pb
        c[7] = 10;  // mb
        c[8] = 14;  // kb
        c[9] = 2;   // numChannels
        BinaryPrimitives.WriteUInt16BigEndian(c.AsSpan(10), 255);   // maxRun
        BinaryPrimitives.WriteUInt32BigEndian(c.AsSpan(12), (uint)MaxFrameBytes); // maxFrameBytes
        BinaryPrimitives.WriteUInt32BigEndian(c.AsSpan(16), 0);     // avgBitRate (unknown)
        BinaryPrimitives.WriteUInt32BigEndian(c.AsSpan(20), AudioFormat.SampleRate);
        return c;
    }

    private static int MaxFrameBytes => (23 + AudioFormat.FrameSamples * 32 + 3 + 7) / 8;
}

/// <summary>MSB-first bit writer over a caller-supplied span.</summary>
public ref struct BitWriter
{
    private readonly Span<byte> _buf;
    private int _bitPos;

    public BitWriter(Span<byte> buf) { _buf = buf; _bitPos = 0; buf.Clear(); }

    public void Write(uint value, int bits)
    {
        for (int i = bits - 1; i >= 0; i--)
        {
            if (((value >> i) & 1) != 0) _buf[_bitPos >> 3] |= (byte)(0x80 >> (_bitPos & 7));
            _bitPos++;
        }
    }

    /// <summary>Returns the byte length (the last partial byte is already zero padded).</summary>
    public int Finish() => (_bitPos + 7) >> 3;
}
