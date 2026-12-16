namespace Kolonka.Audio;

public enum PcmSampleKind { Float32, Int16, Int24, Int32 }

/// <summary>Description of an interleaved capture format (kept independent of NAudio so it is unit-testable).</summary>
public readonly record struct PcmInputFormat(int SampleRate, int Channels, PcmSampleKind Kind)
{
    public int BytesPerSample => Kind switch { PcmSampleKind.Int16 => 2, PcmSampleKind.Int24 => 3, _ => 4 };
    public int BlockAlign => BytesPerSample * Channels;
}
