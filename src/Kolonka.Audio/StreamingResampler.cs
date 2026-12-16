namespace Kolonka.Audio;

/// <summary>
/// Streaming stereo sample-rate converter using 4-point cubic (Catmull-Rom) interpolation.
/// State is kept across calls so block boundaries are seamless. Good enough for 48k/96k to 44.1k music;
/// a higher-quality polyphase filter can replace it later behind the same shape.
/// </summary>
public sealed class StreamingResampler
{
    private readonly double _step;      // input frames consumed per output frame
    private readonly bool _passthrough;
    private float[] _buf = new float[2 * 4096];
    private int _len;                   // frames held in _buf
    private double _pos;                // position of next output, in frames relative to _buf[0]

    public StreamingResampler(int inputRate, int outputRate)
    {
        if (inputRate <= 0 || outputRate <= 0) throw new ArgumentOutOfRangeException(nameof(inputRate));
        _step = (double)inputRate / outputRate;
        _passthrough = inputRate == outputRate;
        Reset();
    }

    public void Reset()
    {
        _len = 1; _buf[0] = 0; _buf[1] = 0; // one frame of lead-in history
        _pos = 1.0;
    }

    /// <summary>Resamples interleaved stereo floats, appending the result to <paramref name="output"/>.</summary>
    public void Process(ReadOnlySpan<float> stereo, List<float> output)
    {
        if (_passthrough)
        {
            for (int i = 0; i < stereo.Length; i++) output.Add(stereo[i]);
            return;
        }
        int inFrames = stereo.Length / 2;
        if ((_len + inFrames) * 2 > _buf.Length)
            Array.Resize(ref _buf, Math.Max(_buf.Length * 2, (_len + inFrames) * 2));
        stereo.Slice(0, inFrames * 2).CopyTo(_buf.AsSpan(_len * 2));
        _len += inFrames;

        while ((int)_pos + 2 < _len)
        {
            int i = (int)_pos;
            float t = (float)(_pos - i);
            for (int c = 0; c < 2; c++)
            {
                float p0 = _buf[(i - 1) * 2 + c], p1 = _buf[i * 2 + c], p2 = _buf[(i + 1) * 2 + c], p3 = _buf[(i + 2) * 2 + c];
                float a = -0.5f * p0 + 1.5f * p1 - 1.5f * p2 + 0.5f * p3;
                float b = p0 - 2.5f * p1 + 2f * p2 - 0.5f * p3;
                float cc = -0.5f * p0 + 0.5f * p2;
                output.Add(((a * t + b) * t + cc) * t + p1);
            }
            _pos += _step;
        }

        int keep = Math.Max(0, (int)_pos - 1);
        if (keep > 0)
        {
            Buffer.BlockCopy(_buf, keep * 2 * sizeof(float), _buf, 0, (_len - keep) * 2 * sizeof(float));
            _len -= keep; _pos -= keep;
        }
    }
}
