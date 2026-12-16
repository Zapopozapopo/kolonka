namespace Kolonka.Audio;

/// <summary>Fixed output format of the capture pipeline: 44.1 kHz, 16-bit, stereo, 352-sample frames.</summary>
public static class AudioFormat
{
    public const int SampleRate = 44100;
    public const int Channels = 2;
    public const int BitsPerSample = 16;
    public const int BytesPerSample = 2;
    /// <summary>Samples (per channel) in one AirPlay/ALAC frame.</summary>
    public const int FrameSamples = 352;
    public const int BytesPerSampleFrame = Channels * BytesPerSample;
    /// <summary>Bytes of PCM in one <see cref="AudioFrame"/> (1408).</summary>
    public const int FrameBytes = FrameSamples * BytesPerSampleFrame;
    public static readonly TimeSpan FrameDuration = TimeSpan.FromSeconds((double)FrameSamples / SampleRate);
}

/// <summary>
/// One 352-sample block of 44.1 kHz/16-bit/stereo interleaved little-endian PCM.
/// <see cref="RtpTimestamp"/> is the sample counter of the first sample (increments by 352 per frame, wraps at 2^32).
/// </summary>
public sealed record AudioFrame(byte[] Pcm, uint RtpTimestamp, int Peak, bool IsSilent)
{
    /// <summary>Peak amplitude 0..1.</summary>
    public double PeakLevel => Peak / 32768.0;
}
