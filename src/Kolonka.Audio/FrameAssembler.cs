using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Kolonka.Audio;

/// <summary>
/// Full conversion chain: any capture format -> 44.1 kHz/16-bit/stereo -> 352-sample <see cref="AudioFrame"/>s
/// with RTP-style sample timestamps and per-frame silence flags. Not thread-safe by itself.
/// </summary>
public sealed class FrameAssembler
{
    private readonly Action<AudioFrame> _sink;
    private readonly int _silencePeak;
    private StreamingResampler? _resampler;
    private PcmInputFormat _fmt;
    private readonly List<float> _tmp = new();
    private readonly List<float> _rs = new();
    private readonly byte[] _pending = new byte[AudioFormat.FrameBytes];
    private int _pendingBytes;
    private uint _timestamp;

    /// <param name="sink">Receives each completed frame.</param>
    /// <param name="startTimestamp">RTP timestamp of the first sample (typically random).</param>
    /// <param name="silencePeak">Frames whose peak |sample| is at or below this (16-bit units) are flagged silent.</param>
    public FrameAssembler(Action<AudioFrame> sink, uint startTimestamp = 0, int silencePeak = 4)
    {
        _sink = sink; _timestamp = startTimestamp; _silencePeak = silencePeak;
    }

    /// <summary>RTP timestamp of the next frame to be emitted.</summary>
    public uint NextTimestamp => _timestamp;
    public int PendingBytes => _pendingBytes;
    private long _emitted;
    /// <summary>Total 44.1 kHz sample frames produced since construction (emitted frames plus the partial one).</summary>
    public long TotalSampleFrames => _emitted * AudioFormat.FrameSamples + _pendingBytes / AudioFormat.BytesPerSampleFrame;

    public void Push(ReadOnlySpan<byte> data, PcmInputFormat fmt)
    {
        if (_resampler == null || fmt != _fmt)
        {
            _fmt = fmt;
            _resampler = new StreamingResampler(fmt.SampleRate, AudioFormat.SampleRate);
        }
        _tmp.Clear(); _rs.Clear();
        SampleConverter.ToStereoFloat(data, fmt, _tmp);
        _resampler.Process(CollectionsMarshal.AsSpan(_tmp), _rs);
        foreach (var v in CollectionsMarshal.AsSpan(_rs))
        {
            BinaryPrimitives.WriteInt16LittleEndian(_pending.AsSpan(_pendingBytes), SampleConverter.ToInt16(v));
            _pendingBytes += 2;
            if (_pendingBytes == _pending.Length) Emit();
        }
    }

    /// <summary>Injects digital silence (keeps the timeline continuous when WASAPI loopback delivers nothing).</summary>
    public void PushSilence(int sampleFrames)
    {
        int bytes = sampleFrames * AudioFormat.BytesPerSampleFrame;
        while (bytes > 0)
        {
            int n = Math.Min(bytes, _pending.Length - _pendingBytes);
            Array.Clear(_pending, _pendingBytes, n);
            _pendingBytes += n; bytes -= n;
            if (_pendingBytes == _pending.Length) Emit();
        }
    }

    private void Emit()
    {
        var pcm = (byte[])_pending.Clone();
        int peak = 0;
        for (int i = 0; i < pcm.Length; i += 2)
        {
            int a = Math.Abs((int)BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(i)));
            if (a > peak) peak = a;
        }
        var frame = new AudioFrame(pcm, _timestamp, peak, peak <= _silencePeak);
        _timestamp += AudioFormat.FrameSamples;
        _emitted++;
        _pendingBytes = 0;
        _sink(frame);
    }
}
