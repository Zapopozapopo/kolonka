using System.Diagnostics;
using Kolonka.Audio;
using Kolonka.Audio.Encoding;
using Kolonka.Core.Streaming;

namespace Kolonka.Cli;

/// <summary>
/// `kolonka bench`: micro-benchmarks of the CPU-relevant send path (no network, no hardware): ALAC encode, RTP packet build + ChaCha20-Poly1305,
/// and the capture-side conversion chain (float 48 kHz -> 44.1 kHz/16-bit frames). Prints ns and bytes allocated per 352-sample frame.
/// One frame is 8.0 ms of audio (125 per second), so ns/frame * 125 is the CPU per second of audio per receiver.
/// </summary>
internal static class BenchCommand
{
    public static int Run(string[] args)
    {
        int n = args.Length > 0 && int.TryParse(args[0], out var x) ? x : 200_000;
        var rnd = new Random(1);
        var pcm = new byte[AudioFormat.FrameBytes];
        rnd.NextBytes(pcm);
        Console.WriteLine($"Kolonka bench, {n:N0} iterations each, {(Environment.Is64BitProcess ? "x64" : "x86")}, .NET {Environment.Version}");

        var enc = new AlacVerbatimEncoder();
        var encBuf = new byte[enc.MaxEncodedSize];
        Measure("ALAC verbatim encode", n, () => enc.Encode(pcm, encBuf));

        int len = enc.Encode(pcm, encBuf);
        var key = new byte[32]; rnd.NextBytes(key);
        using var builder = new AudioPacketBuilder(key, 0x1234);
        ushort seq = 0; uint ts = 0;
        Measure("RTP packet build (allocating Build)", n, () => builder.Build(seq++, ts += 352, encBuf.AsSpan(0, len), false));
var slot = new byte[AudioPacketBuilder.PacketSize(1500)];
Measure("RTP packet build into reused buffer", n, () => builder.Build(seq++, ts += 352, encBuf.AsSpan(0, len), false, slot));

        Measure("encode + build (one receiver)", n, () => { int l = enc.Encode(pcm, encBuf); builder.Build(seq++, ts += 352, encBuf.AsSpan(0, l), false, slot); });

        // Capture side: 10 ms WASAPI buffers of 48 kHz float32 stereo -> 44.1 kHz 16-bit frames (what loopback delivers on most PCs).
        var fmt = new PcmInputFormat(48000, 2, PcmSampleKind.Float32);
        var chunk = new byte[480 * 8];
        for (int i = 0; i < 480 * 2; i++) BitConverter.TryWriteBytes(chunk.AsSpan(i * 4), (float)Math.Sin(i * 0.05) * 0.3f);
        long frames = 0;
        var asm = new FrameAssembler(_ => frames++, 0);
        int chunks = Math.Max(1000, n / 10);
        MeasureCustom("capture chain, per 10 ms of 48 kHz float", chunks, () => asm.Push(chunk, fmt));
        Console.WriteLine($"  (emitted {frames:N0} frames)");
        return 0;
    }

    static void Measure(string name, int n, Action a)
    {
        for (int i = 0; i < 2000; i++) a(); // warm up / tier up
        GC.Collect(); GC.WaitForPendingFinalizers();
        long a0 = GC.GetAllocatedBytesForCurrentThread();
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < n; i++) a();
        sw.Stop();
        long bytes = GC.GetAllocatedBytesForCurrentThread() - a0;
        double ns = sw.Elapsed.TotalMilliseconds * 1e6 / n;
        Console.WriteLine($"{name,-45} {ns,9:N0} ns/frame  {bytes / (double)n,8:N0} B/frame alloc   = {ns * 125 / 1e7:0.000} % of one core per receiver");
    }

    static void MeasureCustom(string name, int n, Action a)
    {
        for (int i = 0; i < 500; i++) a();
        GC.Collect(); GC.WaitForPendingFinalizers();
        long a0 = GC.GetAllocatedBytesForCurrentThread();
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < n; i++) a();
        sw.Stop();
        long bytes = GC.GetAllocatedBytesForCurrentThread() - a0;
        double ns = sw.Elapsed.TotalMilliseconds * 1e6 / n;
        Console.WriteLine($"{name,-45} {ns,9:N0} ns/chunk  {bytes / (double)n,8:N0} B/chunk alloc   = {ns * 100 / 1e7:0.000} % of one core");
    }
}
