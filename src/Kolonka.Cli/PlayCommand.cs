using System.Diagnostics;
using System.Globalization;
using Kolonka.Audio;
using Kolonka.Audio.Encoding;
using Kolonka.Core.Discovery;
using Kolonka.Core.Streaming;

namespace Kolonka.Cli;

internal static class PlayCommand
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>"+30ms", "-30ms", "0.03s" or a bare number of milliseconds.</summary>
    internal static bool TryParseOffsetMs(string s, out double ms)
    {
        s = s.Trim();
        double mult = 1;
        if (s.EndsWith("ms", StringComparison.OrdinalIgnoreCase)) s = s[..^2];
        else if (s.EndsWith('s')) { s = s[..^1]; mult = 1000; }
        bool ok = double.TryParse(s, NumberStyles.Float, Inv, out ms);
        ms *= mult;
        return ok;
    }

    internal static double NormalizeVolume(double v) => v > 1 ? v / 100.0 : v;

    public static async Task<int> RunAsync(string[] args)
    {
        var specs = new List<string>(); bool loopback = false;
        double volume = 0.12, master = 1.0, seconds = 10, latency = 2.0, freq = 440;
        var perVolume = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var perOffset = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        bool verbose = false, pcm = false, noEvents = false, dup = false;
        double pauseAt = -1, pauseFor = 0, dropAt = -1, disableAt = -1, enableAt = -1;
        double D(string s) => double.Parse(s, Inv);
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--tone": loopback = false; break;
                case "--loopback": loopback = true; break;
                case "--device" when i + 1 < args.Length: specs.AddRange(args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)); break;
                case "--volume" when i + 1 < args.Length:
                    {
                        var v = args[++i];
                        int eq = v.LastIndexOf('=');
                        if (eq > 0) perVolume[v[..eq]] = NormalizeVolume(D(v[(eq + 1)..])); else volume = NormalizeVolume(D(v));
                        break;
                    }
                case "--offset" when i + 1 < args.Length:
                    {
                        var v = args[++i];
                        int eq = v.LastIndexOf('=');
                        if (eq <= 0 || !TryParseOffsetMs(v[(eq + 1)..], out var ms)) { Console.Error.WriteLine("Use --offset name=+30ms"); return 1; }
                        perOffset[v[..eq]] = ms;
                        break;
                    }
                case "--master" when i + 1 < args.Length: master = NormalizeVolume(D(args[++i])); break;
                case "--seconds" when i + 1 < args.Length: seconds = D(args[++i]); break;
                case "--latency" when i + 1 < args.Length: latency = D(args[++i]); break;
                case "--freq" when i + 1 < args.Length: freq = D(args[++i]); break;
                case "--pcm": pcm = true; break;
                case "--pause-at" when i + 1 < args.Length: pauseAt = D(args[++i]); break;
                case "--pause-for" when i + 1 < args.Length: pauseFor = D(args[++i]); break;
                case "--drop-at" when i + 1 < args.Length: dropAt = D(args[++i]); break;
                case "--disable-at" when i + 1 < args.Length: disableAt = D(args[++i]); break;
                case "--enable-at" when i + 1 < args.Length: enableAt = D(args[++i]); break;
                case "--no-events": noEvents = true; break;
                case "--dup": dup = true; break; // test: open a second session to the first device (distinct group key)
                case "-v": case "--verbose": verbose = true; break;
                default:
                    if (!args[i].StartsWith('-')) specs.AddRange(args[i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                    else { Console.Error.WriteLine($"Unknown option '{args[i]}'."); return 1; }
                    break;
            }
        }
        volume = NormalizeVolume(volume);
        if (specs.Count == 0) specs.Add("any");

        using var discovery = new MdnsDeviceDiscovery();
        Console.WriteLine("Discovering...");
        var found = (await discovery.DiscoverAsync(TimeSpan.FromSeconds(5))).Where(d => d.IsAirPlay2Audio && d.SupportsTransientPairing).ToList();
        found = DeviceGrouping.CollapseGroups(found).ToList();

        // Resolve each spec to a device; remember the spec text as the key for --volume/--offset overrides.
        var targets = new List<(string Spec, AirPlayDevice Dev)>();
        foreach (var spec in specs)
        {
            if (spec.Equals("all", StringComparison.OrdinalIgnoreCase)) { foreach (var d in found) if (targets.All(t => t.Dev != d)) targets.Add((d.Name, d)); continue; }
            var dev = found.FirstOrDefault(d => spec == "any" || d.Name.Contains(spec, StringComparison.OrdinalIgnoreCase) || d.Model == spec);
            if (dev == null) { Console.Error.WriteLine($"No matching AirPlay 2 device found for '{spec}'."); return 2; }
            if (targets.Any(t => t.Dev == dev)) { Console.Error.WriteLine($"'{spec}' resolves to a device that is already selected."); return 1; }
            targets.Add((spec, dev));
        }
        if (targets.Count == 0) { Console.Error.WriteLine("No AirPlay 2 devices found."); return 2; }
        if (dup) targets.Add((targets[0].Spec + "#2", targets[0].Dev with { DeviceId = "dup-" + targets[0].Dev.DeviceId }));
        foreach (var k in perVolume.Keys.Concat(perOffset.Keys))
            if (!targets.Any(t => t.Spec.Equals(k, StringComparison.OrdinalIgnoreCase) || t.Dev.Name.Contains(k, StringComparison.OrdinalIgnoreCase)))
            { Console.Error.WriteLine($"--volume/--offset refers to '{k}', which is not one of the selected devices."); return 1; }

        Action<string> log = s => { if (verbose) Console.WriteLine("  [log] " + s); };
        var opts = new StreamGroupOptions { LatencySeconds = latency, UseEventChannel = !noEvents };
        IAudioEncoder encoder = new AlacVerbatimEncoder();
        if (pcm) { Console.Error.WriteLine("--pcm is not supported with the group sender (the HomePod does not accept it)."); return 1; }
        await using var group = new StreamGroup(opts, log);
        group.ReceiverChanged += (st, why) =>
        {
            if (why is "volume" or "master volume" or "latency offset") return;
            Console.WriteLine($"\n[state] device {Label(targets, st.Key)}: {st.State} ({why})");
        };
        await group.SetMasterVolumeAsync(master);

        var keys = new List<string>();
        foreach (var (spec, dev) in targets)
        {
            bool Match(string k) => spec.Equals(k, StringComparison.OrdinalIgnoreCase) || dev.Name.Contains(k, StringComparison.OrdinalIgnoreCase);
            double v = perVolume.FirstOrDefault(kv => Match(kv.Key), new(null!, volume)).Value;
            double off = perOffset.FirstOrDefault(kv => Match(kv.Key), new(null!, 0)).Value;
            try
            {
                var st = await group.AddDeviceAsync(dev, v, off);
                keys.Add(st.Key);
                Console.WriteLine($"Device {keys.Count}: model {dev.Model}, osvers {dev.OsVersion} (name/address hidden) volume {v:P0} = {AirPlay2Streamer.VolumeToDb(v * master):0.0} dB, offset {off:+0;-0;0} ms");
            }
            catch (Exception ex) { Console.Error.WriteLine($"Device '{spec}' failed to start: {ex.Message}"); if (targets.Count == 1) return 3; }
        }
        if (keys.Count == 0) return 3;
        Console.WriteLine($"Streaming to {keys.Count} device(s) (ALAC, latency {latency:0.#}s). Source: {(loopback ? "system audio (loopback)" : $"{freq:0} Hz tone")}");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        var lastReport = Stopwatch.StartNew();
        try
        {
            if (loopback)
            {
                using var source = new WasapiLoopbackSource();
                source.Start(null);
                var pump = GroupAudioPump.RunAsync(source, encoder, group, cts.Token);
                while (!pump.IsCompleted) { await Task.Delay(250); Report(group, lastReport); }
                await pump;
            }
            else
            {
                var enc = new byte[encoder.MaxEncodedSize];
                var frame = new byte[AudioFormat.FrameBytes];
                double phase = 0, step = 2 * Math.PI * freq / AudioFormat.SampleRate;
                var clock = Stopwatch.StartNew();
                long n = 0; bool paused = false, dropped = false, disabled = false, enabled = false;
                double dt = (double)AudioFormat.FrameSamples / AudioFormat.SampleRate;
                while (!cts.IsCancellationRequested)
                {
                    double t = clock.Elapsed.TotalSeconds;
                    if (dropAt >= 0 && !dropped && t >= dropAt) { dropped = true; Console.WriteLine("\n[test] dropping control connection of device 1"); (group.GetLink(keys[0]) as ResilientStreamer)?.Current?.SimulateDrop(); }
                    if (disableAt >= 0 && !disabled && t >= disableAt) { disabled = true; Console.WriteLine("\n[test] disabling device 1"); _ = group.SetEnabledAsync(keys[0], false); }
                    if (enableAt >= 0 && !enabled && t >= enableAt) { enabled = true; Console.WriteLine("\n[test] enabling device 1"); _ = group.SetEnabledAsync(keys[0], true); }
                    if (pauseAt >= 0 && !paused && t >= pauseAt)
                    {
                        paused = true; Console.WriteLine($"\n[test] pausing input for {pauseFor:0.#}s");
                        await Task.Delay(TimeSpan.FromSeconds(pauseFor), cts.Token);
                        n = (long)(clock.Elapsed.TotalSeconds / dt);
                    }
                    // Gentle fade-in over 0.5 s so the first sound is not a click.
                    double fade = Math.Min(1.0, n * dt / 0.5);
                    for (int s = 0; s < AudioFormat.FrameSamples; s++)
                    {
                        short v = (short)(Math.Sin(phase) * 0.35 * fade * 32767);
                        phase += step;
                        frame[s * 4] = frame[s * 4 + 2] = (byte)(v & 0xFF);
                        frame[s * 4 + 1] = frame[s * 4 + 3] = (byte)((v >> 8) & 0xFF);
                    }
                    int len = encoder.Encode(frame, enc); // encoded once ...
                    group.SendFrame(enc.AsSpan(0, len));   // ... encrypted per receiver
                    n++;
                    var due = TimeSpan.FromSeconds(n * dt) - clock.Elapsed;
                    if (due > TimeSpan.Zero) await Task.Delay(due, cts.Token);
                    Report(group, lastReport);
                }
            }
        }
        catch (OperationCanceledException) { }
        Console.WriteLine();
        int bad = 0, i2 = 0;
        foreach (var st in group.GetStatus())
        {
            i2++;
            var s = st.Stats;
            Console.WriteLine($"Device {i2}: {st.State}, packets {s.PacketsSent}, timing answered {s.TimingRequests}, retransmit req {s.RetransmitRequests}/sent {s.RetransmitsSent}, feedback ok {s.FeedbackOk}, reconnects {s.Reconnects}, dropped while down {s.DroppedWhileDown}");
            if (st.State != LinkState.Connected && st.Enabled) bad++;
        }
        Console.WriteLine($"Group: frames {group.FramesSent}, gaps skipped {group.Timeline.GapsSkipped}, send errors {group.SendErrors}");
        if (bad > 0) { Console.Error.WriteLine($"FAILED: {bad} device(s) not connected at end"); return 3; }
        Console.WriteLine("RESULT: streamed without protocol errors");
        return 0;
    }

    static string Label(List<(string Spec, AirPlayDevice Dev)> t, string key)
    {
        int i = t.FindIndex(x => GroupKey(x.Dev) == key);
        return i < 0 ? "?" : (i + 1).ToString();
    }
    static string GroupKey(AirPlayDevice d) => StreamGroup.KeyOf(d);

    static void Report(StreamGroup g, Stopwatch w)
    {
        if (w.ElapsedMilliseconds < 1000) return;
        w.Restart();
        Console.Write("\r" + string.Join("  |  ", g.GetStatus().Select((s, i) => $"#{i + 1} {s.State} pkts {s.Stats.PacketsSent} rtx {s.Stats.RetransmitRequests}")) + "   ");
    }
}
