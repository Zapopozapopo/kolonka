using System.Text;
using Kolonka.Audio;
using Kolonka.Audio.Encoding;

namespace Kolonka.Cli;

internal static class CaptureCommand
{
    public static int ListDevices()
    {
        var devs = AudioDevices.ListRenderDevices();
        if (devs.Count == 0) { Console.WriteLine("No active render devices."); return 2; }
        foreach (var d in devs) Console.WriteLine($"{(d.IsDefault ? "*" : " ")} {d.Name}\n    {d.Id}");
        Console.WriteLine("(* = default)");
        return 0;
    }

    public static async Task<int> RunAsync(string[] args)
    {
        double seconds = 5; string? outPath = null, device = null; bool meter = true;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--seconds" && i + 1 < args.Length && double.TryParse(args[++i], out var s)) seconds = s;
            else if (args[i] == "--out" && i + 1 < args.Length) outPath = args[++i];
            else if (args[i] == "--device" && i + 1 < args.Length) device = args[++i];
            else if (args[i] == "--no-meter") meter = false;
            else { Console.Error.WriteLine($"Unknown/invalid option '{args[i]}'."); return 1; }
        }

        string? deviceId = null;
        if (device != null)
        {
            var found = AudioDevices.Find(device);
            if (found == null) { Console.Error.WriteLine($"No render device matches '{device}'. Try 'kolonka devices'."); return 1; }
            deviceId = found.Id;
        }

        using var source = new WasapiLoopbackSource();
        source.StatusChanged += (_, m) => Console.Error.WriteLine($"[source] {m}");
        var encoder = new AlacVerbatimEncoder();
        var pcm = new MemoryStream();
        long frames = 0, silent = 0, alacBytes = 0; int maxPeak = 0;
        double meterPeak = 0; var lastDraw = DateTime.UtcNow;
        var detector = new SilenceDetector(TimeSpan.FromSeconds(2));
        var encBuf = new byte[encoder.MaxEncodedSize];

        source.Start(deviceId);
        Console.WriteLine($"Capturing {seconds:0.#}s of system audio (44.1 kHz/16-bit/stereo, 352-sample frames)...");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        try
        {
            while (true)
            {
                cts.Token.ThrowIfCancellationRequested();
                var f = await source.ReadAsync(cts.Token);
                frames++;
                if (f.IsSilent) silent++;
                maxPeak = Math.Max(maxPeak, f.Peak);
                alacBytes += encoder.Encode(f.Pcm, encBuf);
                detector.Observe(f);
                pcm.Write(f.Pcm);
                meterPeak = Math.Max(meterPeak, f.PeakLevel);
                if (meter && DateTime.UtcNow - lastDraw > TimeSpan.FromMilliseconds(100))
                {
                    lastDraw = DateTime.UtcNow;
                    Console.Write($"\r{Bar(meterPeak)} {20 * Math.Log10(Math.Max(meterPeak, 1e-5)),6:0.0} dBFS {(detector.IsIdle ? "idle" : "    ")}  ");
                    meterPeak = 0;
                }
            }
        }
        catch (OperationCanceledException) { }
        source.Stop();
        if (meter) Console.WriteLine();

        double audioSec = frames * AudioFormat.FrameDuration.TotalSeconds;
        Console.WriteLine($"Captured {frames} frames = {audioSec:0.00}s, silent frames {silent}, peak {maxPeak} ({20 * Math.Log10(Math.Max(maxPeak, 1) / 32768.0):0.0} dBFS), dropped {source.DroppedFrames}");
        if (source.CaptureFormatDescription != null) Console.WriteLine($"Device format: {source.CaptureFormatDescription}");
        if (frames > 0) Console.WriteLine($"ALAC (verbatim): {alacBytes / frames} bytes/frame avg");
        if (outPath != null)
        {
            WriteWav(outPath, pcm.ToArray());
            Console.WriteLine($"Wrote {outPath}");
        }
        return maxPeak > 4 ? 0 : 3; // 3 = captured only silence
    }

    private static string Bar(double level)
    {
        double db = 20 * Math.Log10(Math.Max(level, 1e-5));
        int n = (int)Math.Round(Math.Clamp((db + 60) / 60, 0, 1) * 40);
        return "[" + new string('#', n) + new string(' ', 40 - n) + "]";
    }

    private static void WriteWav(string path, byte[] data)
    {
        using var fs = File.Create(path);
        using var w = new BinaryWriter(fs, Encoding.ASCII);
        w.Write("RIFF"u8); w.Write(36 + data.Length); w.Write("WAVE"u8);
        w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)AudioFormat.Channels);
        w.Write(AudioFormat.SampleRate); w.Write(AudioFormat.SampleRate * AudioFormat.BytesPerSampleFrame);
        w.Write((short)AudioFormat.BytesPerSampleFrame); w.Write((short)AudioFormat.BitsPerSample);
        w.Write("data"u8); w.Write(data.Length); w.Write(data);
    }
}
