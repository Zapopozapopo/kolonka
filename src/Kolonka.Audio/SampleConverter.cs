using System.Buffers.Binary;

namespace Kolonka.Audio;

/// <summary>Converts raw interleaved capture bytes of any common layout into interleaved stereo float [-1,1].</summary>
public static class SampleConverter
{
    /// <summary>Appends stereo float frames (L,R,L,R...) for the whole frames contained in <paramref name="data"/>.</summary>
    public static int ToStereoFloat(ReadOnlySpan<byte> data, PcmInputFormat fmt, List<float> output)
    {
        int frames = data.Length / fmt.BlockAlign;
        int bps = fmt.BytesPerSample;
        Span<float> ch = stackalloc float[Math.Max(fmt.Channels, 2)];
        for (int f = 0; f < frames; f++)
        {
            var frame = data.Slice(f * fmt.BlockAlign, fmt.BlockAlign);
            for (int c = 0; c < fmt.Channels; c++)
                ch[c] = Read(frame.Slice(c * bps, bps), fmt.Kind);
            float l, r;
            switch (fmt.Channels)
            {
                case 1: l = r = ch[0]; break;
                case 2: l = ch[0]; r = ch[1]; break;
                default:
                    // Layout FL FR FC LFE BL BR (SL SR): fold centre into both, surrounds at -3 dB.
                    l = ch[0]; r = ch[1];
                    l += 0.7071f * ch[2]; r += 0.7071f * ch[2];
                    if (fmt.Channels > 5) { l += 0.7071f * ch[4]; r += 0.7071f * ch[5]; }
                    if (fmt.Channels > 7) { l += 0.7071f * ch[6]; r += 0.7071f * ch[7]; }
                    break;
            }
            output.Add(l); output.Add(r);
        }
        return frames;
    }

    private static float Read(ReadOnlySpan<byte> b, PcmSampleKind kind) => kind switch
    {
        PcmSampleKind.Float32 => BinaryPrimitives.ReadSingleLittleEndian(b),
        PcmSampleKind.Int16 => BinaryPrimitives.ReadInt16LittleEndian(b) / 32768f,
        PcmSampleKind.Int24 => (((b[2] << 24) | (b[1] << 16) | (b[0] << 8)) >> 8) / 8388608f,
        _ => BinaryPrimitives.ReadInt32LittleEndian(b) / 2147483648f,
    };

    /// <summary>Float [-1,1] to rounded, clipped 16-bit.</summary>
    public static short ToInt16(float v)
    {
        float s = v * 32768f;
        if (s >= 32767f) return short.MaxValue;
        if (s <= -32768f) return short.MinValue;
        return (short)MathF.Round(s);
    }
}
