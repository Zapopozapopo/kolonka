using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Kolonka.AppCore.Services;
using Kolonka.AppCore.Settings;
using Kolonka.Audio;
using Kolonka.Core.Discovery;
using Kolonka.Core.Streaming;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Kolonka.Cli;

/// <summary>
/// `kolonka latency-sweep [name|any] [--fake] [--latencies 5,2,1,0.5] [--seconds 60] [--volume 0.1] [--source tone|loopback] [--csv file]
/// [--timer] [--thread] [--gc] [--all-tunings] [--no-mmcss] [--none] [--poll-capture] [--stress N]`. Defaults are the product defaults.
/// For each playout delay: runs the product's streaming engine (<see cref="ReceiverService"/>: source -> ALAC -> StreamGroup -> ResilientStreamer)
/// for N seconds at low volume and prints objective metrics (retransmits, send pacing, GC, CPU, memory, reconnects, what the receiver reported).
/// <c>--fake</c> uses an in-process UDP sink instead of the speaker: measures only the Windows side. The tuning switches toggle the pump
/// optimisations (<see cref="PumpTuning"/>) off for A/B comparisons.
/// </summary>
internal static class LatencySweepCommand
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static async Task<int> RunAsync(string[] args)
    {
        string spec = "any", source = "tone", csv = "";
        double seconds = 60, volume = 0.10;
        var latencies = new List<double> { 5, 2, 1.5, 1, 0.75, 0.5, 0.35, 0.25 };
        bool fake = false, quietPlayback = false, pollCapture = false; int stress = 0;
        var tuning = PumpTuning.Default;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--fake": fake = true; break;
                case "--seconds" when i + 1 < args.Length: seconds = double.Parse(args[++i], Inv); break;
                case "--volume" when i + 1 < args.Length: volume = PlayCommand.NormalizeVolume(double.Parse(args[++i], Inv)); break;
                case "--source" when i + 1 < args.Length: source = args[++i]; break;
                case "--csv" when i + 1 < args.Length: csv = args[++i]; break;
                case "--latencies" when i + 1 < args.Length: latencies = args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries).Select(s => double.Parse(s, Inv)).ToList(); break;
                case "--timer": tuning = tuning with { HighResTimer = true }; break;
                case "--no-mmcss": tuning = tuning with { Mmcss = false }; break;
                case "--thread": tuning = tuning with { DedicatedThread = true }; break;
                case "--gc": tuning = tuning with { SustainedLowLatencyGc = true }; break;
                case "--all-tunings": tuning = PumpTuning.All; break;
                case "--none": tuning = PumpTuning.None; break;
                case "--stress" when i + 1 < args.Length: stress = int.Parse(args[++i], Inv); break; // N normal-priority busy threads competing for the CPUs (stress test of the pump priority)
                case "--poll-capture": pollCapture = true; break; // loopback: NAudio default 50 ms polling instead of event-driven
                case "--quiet-playback": quietPlayback = true; break; // loopback source: play an inaudible (about -55 dBFS) tone on the default output so the capture has data
                default:
                    if (!args[i].StartsWith('-')) spec = args[i];
                    else { Console.Error.WriteLine("Unknown option '" + args[i] + "'."); return 1; }
                    break;
            }
        }
        if (volume > 0.2) { Console.Error.WriteLine("Refusing to sweep louder than 20 %."); return 1; }
        if (latencies.Any(l => l < StreamGroup.MinLatencySeconds)) { Console.Error.WriteLine($"Latencies must be >= {StreamGroup.MinLatencySeconds} s."); return 1; }

        AirPlayDevice dev;
        Socket? sinkSock = null; IPEndPoint? sink = null; long sinkPackets = 0;
        if (fake)
        {
            sinkSock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            sinkSock.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            sink = (IPEndPoint)sinkSock.LocalEndPoint!;
            var s = sinkSock; var buf = new byte[2048];
            _ = Task.Run(() => { try { while (true) { s.Receive(buf); Interlocked.Increment(ref sinkPackets); } } catch { } });
            dev = AirPlayDevice.FromTxt("Sweep fake", null, 7000, new[] { IPAddress.Loopback }, new Dictionary<string, string> { ["deviceid"] = "sweep-fake" });
        }
        else
        {
            using var discovery = new MdnsDeviceDiscovery();
            var found = (await discovery.DiscoverAsync(TimeSpan.FromSeconds(5))).Where(d => d.IsAirPlay2Audio && d.SupportsTransientPairing).ToList();
            var d0 = found.FirstOrDefault(d => spec == "any" || d.Name.Contains(spec, StringComparison.OrdinalIgnoreCase));
            if (d0 == null) { Console.Error.WriteLine("No matching AirPlay 2 device."); return 2; }
            dev = d0;
        }

        Console.WriteLine($"latency-sweep: {(fake ? "FAKE in-process receiver (Windows side only)" : "real receiver (name hidden)")}, {seconds:0}s per latency, volume {volume:P0}, source {source}, tuning timer={tuning.HighResTimer} mmcss={tuning.Mmcss} thread={tuning.DedicatedThread} gc={tuning.SustainedLowLatencyGc}");
        Console.WriteLine($"runtime: {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}, server GC {System.Runtime.GCSettings.IsServerGC}, cores {Environment.ProcessorCount}");
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        WasapiOut? quiet = null;
        if (source == "loopback" && quietPlayback)
        {
            var gen = new SignalGenerator(44100, 2) { Type = SignalGeneratorType.Sin, Frequency = 220, Gain = 0.0018 }; // about -55 dBFS
            quiet = new WasapiOut(AudioClientShareMode.Shared, 50);
            quiet.Init(gen.ToWaveProvider16()); quiet.Play();
        }

        var stressCts = new CancellationTokenSource();
        for (int k = 0; k < stress; k++) new Thread(() => { double x = 1; while (!stressCts.IsCancellationRequested) { for (int j = 0; j < 100000; j++) x = x * 1.0000001 + 1e-9; if (x < 0) Console.Write(""); } }) { IsBackground = true }.Start();
        if (stress > 0) Console.WriteLine($"stress: {stress} busy threads at normal priority");
        var rows = new List<Row>();
        foreach (var lat in latencies)
        {
            if (cts.IsCancellationRequested) break;
            Row? row = null;
            try { row = await RunOneAsync(dev, lat, seconds, volume, source, tuning, sink, pollCapture, cts.Token); }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { Console.WriteLine($"  latency {lat:0.##}s: FAILED to run: {LogRedactor.Redact(ex.Message)}"); }
            if (row != null) rows.Add(row);
            try { await Task.Delay(fake ? 300 : 3000, cts.Token); } catch (OperationCanceledException) { break; }
        }
        stressCts.Cancel();
        quiet?.Dispose();
        sinkSock?.Dispose();

        Console.WriteLine();
        Console.WriteLine("SUMMARY (iv = time between frames handed to the sender, ideal 7.98 ms; cost = time inside SendFrame; pkt = per-packet encrypt+send)");
        Console.WriteLine("lat(s) rtx_req rtx_pkts miss  rtx/min  recon drop  iv p50/p99/p99.9/max (ms)      >16ms  cost p99/max  pkt p99/max   cpu%  gc0/1/2 pause(ms)  KB/s   WS(MB)");
        foreach (var r in rows)
            Console.WriteLine($"{r.Lat,5:0.##}  {r.RtxReq,7} {r.RtxPkts,8} {r.RtxMiss,4} {r.RtxPerMin,8:0.0}  {r.Reconnects,4} {r.DroppedDown,4}  {r.IvP50,5:0.0}/{r.IvP99,5:0.0}/{r.IvP999,5:0.0}/{r.IvMax,6:0.0}       {r.IvOver16,5}  {r.CostP99,5:0.00}/{r.CostMax,5:0.00}  {r.PktP99,5:0.00}/{r.PktMax,5:0.00}  {r.Cpu,5:0.00}  {r.Gc0}/{r.Gc1}/{r.Gc2} {r.GcPauseMs,8:0.0}  {r.AllocKbPerS,5:0}  {r.Ws0:0}->{r.Ws1:0}");
        if (csv.Length > 0)
        {
            var sb = new StringBuilder(); sb.AppendLine(Row.CsvHeader);
            foreach (var r in rows) sb.AppendLine(r.ToCsv());
            File.WriteAllText(csv, sb.ToString());
            Console.WriteLine("CSV written: " + csv);
        }
        return rows.Count > 0 && rows.All(r => r.Reconnects == 0) ? 0 : 3;
    }

    sealed record Row(double Lat, double Seconds, long Packets, long RtxReq, long RtxPkts, long RtxSent, long RtxMiss, double RtxPerMin, long TimingReq, double TrP99, double TrMax,
        long Feedback, long Events, int Reconnects, long DroppedDown, long Gaps, long SendErrors, long SrcDropped,
        double IvP50, double IvP99, double IvP999, double IvMax, long IvOver16, long IvOver32, double CostP99, double CostMax, double PktP99, double PktMax,
        double Cpu, int Gc0, int Gc1, int Gc2, double GcPauseMs, double AllocKbPerS, double Ws0, double Ws1, int Threads)
    {
        public const string CsvHeader = "latency_s,seconds,packets,rtx_req,rtx_pkts,rtx_sent,rtx_miss,rtx_per_min,timing_req,timing_reply_p99_ms,timing_reply_max_ms,feedback_ok,events,reconnects,dropped_down,gaps_skipped,send_errors,src_dropped," +
            "iv_p50_ms,iv_p99_ms,iv_p999_ms,iv_max_ms,iv_over16,iv_over32,cost_p99_ms,cost_max_ms,pkt_p99_ms,pkt_max_ms,cpu_pct_core,gc0,gc1,gc2,gc_pause_ms,alloc_kb_per_s,ws_mb_start,ws_mb_end,threads";

        public string ToCsv() => string.Join(",", new object[]
        {
            Lat, Seconds.ToString("0.0", Inv), Packets, RtxReq, RtxPkts, RtxSent, RtxMiss, RtxPerMin.ToString("0.0", Inv), TimingReq, TrP99.ToString("0.00", Inv), TrMax.ToString("0.00", Inv), Feedback, Events, Reconnects,
            DroppedDown, Gaps, SendErrors, SrcDropped, IvP50.ToString("0.0", Inv), IvP99.ToString("0.0", Inv), IvP999.ToString("0.0", Inv), IvMax.ToString("0.0", Inv), IvOver16, IvOver32,
            CostP99.ToString("0.00", Inv), CostMax.ToString("0.00", Inv), PktP99.ToString("0.00", Inv), PktMax.ToString("0.00", Inv), Cpu.ToString("0.00", Inv), Gc0, Gc1, Gc2,
            GcPauseMs.ToString("0.0", Inv), AllocKbPerS.ToString("0", Inv), Ws0.ToString("0", Inv), Ws1.ToString("0", Inv), Threads,
        }.Select(o => Convert.ToString(o, Inv)));
    }

    static async Task<Row> RunOneAsync(AirPlayDevice dev, double latency, double seconds, double volume, string source, PumpTuning tuning, IPEndPoint? sink, bool pollCapture, CancellationToken ct)
    {
        var log = new List<string>();
        ReceiverLinkFactory? factory = sink != null ? (d, o, l, c) => Task.FromResult<IReceiverLink>(new SoakCommand.LoopbackLink(sink)) : null;
        Func<string?, IAudioSource> sf = id => source == "loopback" ? new WasapiLoopbackSource(eventDriven: !pollCapture, mmcss: tuning.Mmcss) : new ToneSource();
        await using var svc = new ReceiverService(s => { lock (log) log.Add(s); }, sf, factory, tuning);
        await svc.ConfigureAsync(new AudioOptions(source == "loopback" ? null : ToneSource.SourceId, latency, SilenceMode.KeepStreaming, 30));
        await svc.ConnectAsync(dev, volume, 0, ct);
        Console.WriteLine($"  latency {latency:0.##}s: connected, streaming {seconds:0}s ...");

        // settle 2 s (JIT warm-up, first sync packets), then measure
        await Task.Delay(2000, ct);
        var grp = svc.Group!;
        var proc = Process.GetCurrentProcess();
        proc.Refresh();
        var cpu0 = proc.TotalProcessorTime; double ws0 = proc.WorkingSet64 / 1048576.0;
        int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
        long alloc0 = GC.GetTotalAllocatedBytes(false); var pause0 = GC.GetTotalPauseDuration();
        grp.SendInterval.Reset(); grp.SendCost.Reset();
        var st0 = svc.GetStatus().FirstOrDefault()?.Stats ?? new ReceiverStats();
        var streamer0 = (grp.GetLink(StreamGroup.KeyOf(dev)) as ResilientStreamer)?.Current;
        streamer0?.PacketCost.Reset(); streamer0?.TimingReplyDelay.Reset();
        long gaps0 = grp.Timeline.GapsSkipped, err0 = grp.SendErrors, drop0 = svc.Source?.DroppedFrames ?? 0;
        var wall = Stopwatch.StartNew();
        try { await Task.Delay(TimeSpan.FromSeconds(seconds), ct); } catch (OperationCanceledException) { }
        double secs = wall.Elapsed.TotalSeconds;
        proc.Refresh();
        var cpu1 = proc.TotalProcessorTime;
        var stat = svc.GetStatus().First();
        var st1 = stat.Stats;
        var streamer = (grp.GetLink(StreamGroup.KeyOf(dev)) as ResilientStreamer)?.Current;
        var observed = streamer?.Observed.ToArray() ?? Array.Empty<string>();
        var streamResp = streamer == null ? "" : string.Join(", ", streamer.StreamResponse.Where(kv => kv.Key is "type" or "arrivalToRenderLatencyMs" or "audioBufferSize").Select(kv => $"{kv.Key}={kv.Value}"));
        var iv = grp.SendInterval; var cost = grp.SendCost; var pkt = streamer?.PacketCost; var tr = streamer?.TimingReplyDelay;
        var row = new Row(latency, secs, st1.PacketsSent - st0.PacketsSent, st1.RetransmitRequests - st0.RetransmitRequests, st1.RetransmitPacketsRequested - st0.RetransmitPacketsRequested,
            st1.RetransmitsSent - st0.RetransmitsSent, st1.RetransmitMisses - st0.RetransmitMisses, (st1.RetransmitRequests - st0.RetransmitRequests) / secs * 60,
            st1.TimingRequests - st0.TimingRequests, tr?.PercentileMs(99) ?? 0, tr?.MaxMs ?? 0, st1.FeedbackOk - st0.FeedbackOk, st1.EventMessages - st0.EventMessages,
            st1.Reconnects, st1.DroppedWhileDown - st0.DroppedWhileDown, grp.Timeline.GapsSkipped - gaps0, grp.SendErrors - err0, (svc.Source?.DroppedFrames ?? 0) - drop0,
            iv.PercentileMs(50), iv.PercentileMs(99), iv.PercentileMs(99.9), iv.MaxMs, iv.CountAbove(16), iv.CountAbove(32), cost.PercentileMs(99), cost.MaxMs,
            pkt?.PercentileMs(99) ?? 0, pkt?.MaxMs ?? 0, (cpu1 - cpu0).TotalSeconds / secs * 100, GC.CollectionCount(0) - g0, GC.CollectionCount(1) - g1, GC.CollectionCount(2) - g2,
            (GC.GetTotalPauseDuration() - pause0).TotalMilliseconds, (GC.GetTotalAllocatedBytes(false) - alloc0) / 1024.0 / secs, ws0, proc.WorkingSet64 / 1048576.0, proc.Threads.Count);
        Console.WriteLine($"    state {stat.State}, packets {row.Packets}, rtx req {row.RtxReq} ({row.RtxPkts} pkts, {row.RtxMiss} missed), reconnects {row.Reconnects}, iv p99 {row.IvP99:0.0} ms max {row.IvMax:0.0} ms, cpu {row.Cpu:0.00} %");
        if (streamResp.Length > 0) Console.WriteLine("    SETUP stream reply: " + streamResp);
        foreach (var o in observed) Console.WriteLine("    observed: " + LogRedactor.Redact(o));
        lock (log) foreach (var l in log.Where(l => l.Contains("fail", StringComparison.OrdinalIgnoreCase) || l.Contains("lost") || l.Contains("disconnected") || l.Contains("dropped soon")))
            Console.WriteLine("    log: " + LogRedactor.Redact(l));
        return row;
    }
}
