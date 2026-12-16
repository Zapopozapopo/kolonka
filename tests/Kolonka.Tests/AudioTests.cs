using System.Buffers.Binary;
using Kolonka.Audio;
using Kolonka.Audio.Encoding;

namespace Kolonka.Tests;

public class AudioTests
{
    // ---------- helpers ----------
    private static byte[] SineFloat(int rate, int channels, double freq, int frames, double amp = 0.5, int startFrame = 0)
    {
        var b = new byte[frames * channels * 4];
        for (int i = 0; i < frames; i++)
        {
            float v = (float)(amp * Math.Sin(2 * Math.PI * freq * (startFrame + i) / rate));
            for (int c = 0; c < channels; c++)
                BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan((i * channels + c) * 4), v);
        }
        return b;
    }

    private static List<AudioFrame> Run(byte[] data, PcmInputFormat fmt, int chunkFrames = 480, uint start = 0)
    {
        var frames = new List<AudioFrame>();
        var asm = new FrameAssembler(frames.Add, start);
        int chunkBytes = chunkFrames * fmt.BlockAlign;
        for (int o = 0; o < data.Length; o += chunkBytes)
            asm.Push(data.AsSpan(o, Math.Min(chunkBytes, data.Length - o)), fmt);
        return frames;
    }

    private static short[] Samples(IEnumerable<AudioFrame> frames) =>
        frames.SelectMany(f => Enumerable.Range(0, f.Pcm.Length / 2).Select(i => BinaryPrimitives.ReadInt16LittleEndian(f.Pcm.AsSpan(i * 2)))).ToArray();

    // ---------- format conversion / resampling ----------
    [Fact]
    public void Resample48kFloatTo44k_PreservesFrequencyAndAmplitude()
    {
        const double freq = 1000;
        var frames = Run(SineFloat(48000, 2, freq, 48000), new PcmInputFormat(48000, 2, PcmSampleKind.Float32));
        var s = Samples(frames);
        // ~1 s of audio, quantised to whole 352-sample frames
        Assert.InRange(s.Length / 2, 44100 - 2 * 352, 44100 + 10);
        // left channel, skip 1000 samples of start-up
        var left = Enumerable.Range(1000, 40000).Select(i => (int)s[i * 2]).ToArray();
        Assert.InRange(left.Max(), 16384 - 150, 16384 + 150);   // 0.5 * 32768
        Assert.InRange(left.Min(), -16384 - 150, -16384 + 150);
        int crossings = 0;
        for (int i = 1; i < left.Length; i++) if (left[i - 1] < 0 && left[i] >= 0) crossings++;
        double measured = crossings / (left.Length / 44100.0);
        Assert.InRange(measured, freq - 5, freq + 5);
    }

    [Fact]
    public void Resample_IsSeamlessAcrossChunkSizes()
    {
        var data = SineFloat(48000, 2, 440, 24000);
        var fmt = new PcmInputFormat(48000, 2, PcmSampleKind.Float32);
        var a = Samples(Run(data, fmt, 480));
        var b = Samples(Run(data, fmt, 77));
        int n = Math.Min(a.Length, b.Length);
        Assert.True(n > 20000);
        for (int i = 0; i < n; i++) Assert.True(Math.Abs(a[i] - b[i]) <= 1, $"sample {i}: {a[i]} vs {b[i]}");
    }

    [Fact]
    public void Resample_44100IsPassthroughBitExact()
    {
        var fmt = new PcmInputFormat(44100, 2, PcmSampleKind.Int16);
        var src = new byte[AudioFormat.FrameBytes * 3];
        for (int i = 0; i < src.Length / 2; i++) BinaryPrimitives.WriteInt16LittleEndian(src.AsSpan(i * 2), (short)(i * 7 - 9000));
        var frames = Run(src, fmt, 100);
        Assert.Equal(3, frames.Count);
        Assert.Equal(src, frames.SelectMany(f => f.Pcm).ToArray());
    }

    [Fact]
    public void MonoIsDuplicatedToBothChannels()
    {
        var fmt = new PcmInputFormat(44100, 1, PcmSampleKind.Int16);
        var src = new byte[AudioFormat.FrameSamples * 2];
        for (int i = 0; i < AudioFormat.FrameSamples; i++) BinaryPrimitives.WriteInt16LittleEndian(src.AsSpan(i * 2), (short)(i * 10));
        var s = Samples(Run(src, fmt));
        for (int i = 0; i < AudioFormat.FrameSamples; i++) { Assert.Equal(i * 10, s[2 * i]); Assert.Equal(i * 10, s[2 * i + 1]); }
    }

    [Fact]
    public void Int24AndInt32ConvertTo16Bit()
    {
        var l = new List<float>();
        // 24-bit: +0.5 = 0x400000, -0.5 = 0xC00000 ; stereo
        SampleConverter.ToStereoFloat(new byte[] { 0x00, 0x00, 0x40, 0x00, 0x00, 0xC0 }, new PcmInputFormat(44100, 2, PcmSampleKind.Int24), l);
        Assert.Equal(0.5f, l[0], 5); Assert.Equal(-0.5f, l[1], 5);
        l.Clear();
        SampleConverter.ToStereoFloat(new byte[] { 0, 0, 0, 0x40, 0, 0, 0, 0xC0 }, new PcmInputFormat(44100, 2, PcmSampleKind.Int32), l);
        Assert.Equal(0.5f, l[0], 5); Assert.Equal(-0.5f, l[1], 5);
    }

    [Fact]
    public void SurroundIsFoldedToStereo()
    {
        // 5.1 frame: FL=0.2 FR=0.4 FC=0.2 LFE=1 BL=0 BR=0 -> L=0.2+0.1414, R=0.4+0.1414, LFE ignored
        var b = new byte[6 * 4];
        float[] v = { 0.2f, 0.4f, 0.2f, 1f, 0f, 0f };
        for (int i = 0; i < 6; i++) BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(i * 4), v[i]);
        var l = new List<float>();
        SampleConverter.ToStereoFloat(b, new PcmInputFormat(48000, 6, PcmSampleKind.Float32), l);
        Assert.Equal(0.3414f, l[0], 3); Assert.Equal(0.5414f, l[1], 3);
    }

    [Fact]
    public void FloatIsClippedNotWrapped()
    {
        Assert.Equal(short.MaxValue, SampleConverter.ToInt16(1.5f));
        Assert.Equal(short.MinValue, SampleConverter.ToInt16(-3f));
        Assert.Equal(0, SampleConverter.ToInt16(0f));
    }

    // ---------- framing ----------
    [Fact]
    public void FramesAre352SamplesWithIncrementingTimestamps()
    {
        var fmt = new PcmInputFormat(44100, 2, PcmSampleKind.Float32);
        var frames = Run(SineFloat(44100, 2, 440, 44100), fmt, 441, start: 1000);
        Assert.Equal(44100 / 352, frames.Count); // 125 whole frames
        Assert.All(frames, f => Assert.Equal(1408, f.Pcm.Length));
        for (int i = 0; i < frames.Count; i++) Assert.Equal((uint)(1000 + i * 352), frames[i].RtpTimestamp);
    }

    [Fact]
    public void TimestampWrapsAt32Bits()
    {
        var frames = new List<AudioFrame>();
        var asm = new FrameAssembler(frames.Add, uint.MaxValue - 351);
        asm.PushSilence(352 * 2);
        Assert.Equal(uint.MaxValue - 351, frames[0].RtpTimestamp);
        Assert.Equal(0u, frames[1].RtpTimestamp);
        Assert.Equal(352u, asm.NextTimestamp);
    }

    [Fact]
    public void PartialDataIsHeldUntilFrameIsComplete()
    {
        var frames = new List<AudioFrame>();
        var asm = new FrameAssembler(frames.Add);
        asm.PushSilence(351);
        Assert.Empty(frames);
        asm.PushSilence(1);
        Assert.Single(frames);
        Assert.Equal(0, asm.PendingBytes);
    }

    // ---------- silence ----------
    [Fact]
    public void SilenceFlagFollowsPeak()
    {
        var frames = new List<AudioFrame>();
        var asm = new FrameAssembler(frames.Add, 0, silencePeak: 4);
        asm.PushSilence(352);
        var fmt = new PcmInputFormat(44100, 2, PcmSampleKind.Int16);
        var quiet = new byte[AudioFormat.FrameBytes]; quiet[0] = 3;                 // peak 3 -> silent
        var loud = new byte[AudioFormat.FrameBytes]; loud[100] = 50;                // peak 50
        asm.Push(quiet, fmt); asm.Push(loud, fmt);
        Assert.True(frames[0].IsSilent); Assert.True(frames[1].IsSilent); Assert.False(frames[2].IsSilent);
        Assert.Equal(50, frames[2].Peak);
    }

    [Fact]
    public void SilenceDetectorGoesIdleAfterHangTimeAndResumes()
    {
        var det = new SilenceDetector(TimeSpan.FromMilliseconds(100)); // ceil(100ms / 7.98ms) = 13 frames
        var silent = new AudioFrame(new byte[AudioFormat.FrameBytes], 0, 0, true);
        var loud = new AudioFrame(new byte[AudioFormat.FrameBytes], 0, 9000, false);
        for (int i = 0; i < 12; i++) Assert.False(det.Observe(silent));
        Assert.True(det.Observe(silent));
        Assert.True(det.IsIdle);
        Assert.False(det.Observe(loud));
        Assert.Equal(0, det.ConsecutiveSilentFrames);
    }

    // ---------- ALAC / PCM encoders ----------
    /// <summary>Independent reference decoder for verbatim ALAC stereo frames (written from the bitstream layout).</summary>
    private static short[] DecodeVerbatimAlac(byte[] data, out int samples)
    {
        int pos = 0;
        uint Bits(int n) { uint v = 0; for (int i = 0; i < n; i++, pos++) v = (v << 1) | (uint)((data[pos >> 3] >> (7 - (pos & 7))) & 1); return v; }
        Assert.Equal(1u, Bits(3));      // ID_CPE
        Bits(4); Assert.Equal(0u, Bits(12));
        uint hasSize = Bits(1);
        Assert.Equal(0u, Bits(2));      // no shifted bytes
        Assert.Equal(1u, Bits(1));      // not compressed
        samples = hasSize == 1 ? (int)Bits(32) : AudioFormat.FrameSamples;
        var pcm = new short[samples * 2];
        for (int i = 0; i < pcm.Length; i++) pcm[i] = (short)Bits(16);
        Assert.Equal(7u, Bits(3));      // ID_END
        return pcm;
    }

    [Fact]
    public void AlacVerbatimRoundTrips()
    {
        var rnd = new Random(1234);
        var pcm = new byte[AudioFormat.FrameBytes];
        rnd.NextBytes(pcm);
        var enc = new AlacVerbatimEncoder();
        var buf = new byte[enc.MaxEncodedSize];
        int n = enc.Encode(pcm, buf);
        Assert.Equal(1412, n);
        var decoded = DecodeVerbatimAlac(buf.AsSpan(0, n).ToArray(), out int samples);
        Assert.Equal(352, samples);
        for (int i = 0; i < decoded.Length; i++)
            Assert.Equal(BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(i * 2)), decoded[i]);
    }

    [Fact]
    public void AlacFrameHasKnownHeaderBytes()
    {
        // 001 0000 000000000000 0 00 1 -> 0x20 0x00 0x02|first sample bit
        var enc = new AlacVerbatimEncoder();
        var buf = new byte[enc.MaxEncodedSize];
        enc.Encode(new byte[AudioFormat.FrameBytes], buf); // all-zero PCM
        Assert.Equal(0x20, buf[0]); Assert.Equal(0x00, buf[1]); Assert.Equal(0x02, buf[2]);
        Assert.Equal(1, buf[1410] & 1); Assert.Equal(0xC0, buf[1411]); // ID_END (111) straddles the last two bytes
    }

    [Fact]
    public void AlacMagicCookieDescribesTheStream()
    {
        var c = AlacVerbatimEncoder.MagicCookie();
        Assert.Equal(24, c.Length);
        Assert.Equal(352u, BinaryPrimitives.ReadUInt32BigEndian(c.AsSpan(0)));
        Assert.Equal(16, c[5]); Assert.Equal(2, c[9]);
        Assert.Equal(44100u, BinaryPrimitives.ReadUInt32BigEndian(c.AsSpan(20)));
        Assert.True(BinaryPrimitives.ReadUInt32BigEndian(c.AsSpan(12)) >= 1411);
    }

    [Fact]
    public void EncoderRejectsWrongFrameSize()
    {
        Assert.Throws<ArgumentException>(() => new AlacVerbatimEncoder().Encode(new byte[100], new byte[2000]));
        Assert.Throws<ArgumentException>(() => new PcmBigEndianEncoder().Encode(new byte[100], new byte[2000]));
    }

    [Fact]
    public void PcmEncoderSwapsToBigEndian()
    {
        var pcm = new byte[AudioFormat.FrameBytes];
        BinaryPrimitives.WriteInt16LittleEndian(pcm, 0x1234);
        var o = new PcmBigEndianEncoder().Encode(new AudioFrame(pcm, 0, 0, false));
        Assert.Equal(AudioFormat.FrameBytes, o.Length);
        Assert.Equal(0x12, o[0]); Assert.Equal(0x34, o[1]);
    }

    // ---------- ring buffer ----------
    private static AudioFrame F(uint ts) => new(new byte[AudioFormat.FrameBytes], ts, 0, true);

    [Fact]
    public void FrameBufferIsFifo()
    {
        var b = new FrameBuffer(8);
        for (uint i = 0; i < 5; i++) b.Write(F(i));
        Assert.Equal(5, b.Count);
        for (uint i = 0; i < 5; i++) { Assert.True(b.TryRead(out var f)); Assert.Equal(i, f.RtpTimestamp); }
        Assert.False(b.TryRead(out _));
    }

    [Fact]
    public void FrameBufferDropsOldestWhenFull()
    {
        var b = new FrameBuffer(4);
        for (uint i = 0; i < 10; i++) b.Write(F(i));
        Assert.Equal(4, b.Count);
        Assert.Equal(6, b.DroppedFrames);
        Assert.True(b.TryRead(out var f)); Assert.Equal(6u, f.RtpTimestamp);
    }

    [Fact]
    public async Task FrameBufferReadAsyncWaitsForWriter()
    {
        var b = new FrameBuffer(4);
        var read = b.ReadAsync().AsTask();
        await Task.Delay(50);
        Assert.False(read.IsCompleted);
        b.Write(F(42));
        Assert.Equal(42u, (await read.WaitAsync(TimeSpan.FromSeconds(2))).RtpTimestamp);
    }

    [Fact]
    public async Task FrameBufferReadAsyncHonoursCancellation()
    {
        var b = new FrameBuffer(4);
        using var cts = new CancellationTokenSource(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await b.ReadAsync(cts.Token));
    }

    [Fact]
    public async Task FrameBufferSurvivesConcurrentProducerAndConsumer()
    {
        var b = new FrameBuffer(1024);
        const int total = 20000;
        var producer = Task.Run(() => { for (uint i = 0; i < total; i++) { b.Write(F(i)); if (i % 512 == 0) Thread.Yield(); } });
        uint expected = 0; long got = 0;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (got + b.DroppedFrames < total)
        {
            var f = await b.ReadAsync(cts.Token);
            Assert.True(f.RtpTimestamp >= expected); // monotonic even if drops happened
            expected = f.RtpTimestamp + 1; got++;
        }
        await producer;
        Assert.Equal(total, got + b.DroppedFrames);
    }

    [Fact]
    public void FrameBufferClearAndComplete()
    {
        var b = new FrameBuffer(4);
        b.Write(F(1)); b.Write(F(2));
        Assert.Equal(2, b.Clear());
        Assert.Equal(0, b.Count);
        b.Complete();
        Assert.ThrowsAsync<System.Threading.Channels.ChannelClosedException>(async () => await b.ReadAsync());
    }
}
