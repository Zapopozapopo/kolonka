using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Kolonka.Audio;
using Kolonka.AppCore.Services;
using Kolonka.AppCore.Settings;
using Kolonka.Core.Discovery;
using Kolonka.Core.Streaming;

namespace Kolonka.Cli;

/// <summary>
/// `kolonka soak [name|any] [--fake] [--rooms N] [--seconds 180] [--cycle 20] [--volume 0.08] [--sample 10]`: leak/CPU soak of the app's real
/// streaming engine (<see cref="ReceiverService"/>: tone source + encode + StreamGroup). Repeats connect, stream a quiet tone for <c>--cycle</c>
/// seconds, disconnect (what toggling a speaker does in the tray app) for <c>--seconds</c> in total, printing process memory, threads, handles and
/// CPU every <c>--sample</c> seconds, then a first-vs-last summary.
/// <para><c>--fake</c> replaces the receiver by an in-process link that builds the real encrypted RTP packets and sends them over UDP loopback to a
/// discard socket: no hardware needed, covers everything except the TCP/RTSP session.</para>
/// </summary>
internal static class SoakCommand
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    internal sealed class LoopbackLink : IReceiverLink
    {
        readonly AudioPacketBuilder _builder = new(new byte[32], 1);
        readonly Socket _sock = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        readonly SocketAddress _to;
        readonly byte[] _slot = new byte[AudioPacketBuilder.PacketSize(1500)];
        ushort _seq;
        long _packets;
        public LoopbackLink(IPEndPoint sink) { _to = sink.Serialize(); }
        public bool IsConnected => true;
        public double LatencyOffsetSeconds { get; set; }
        public event Action<LinkState, string>? LinkStateChanged { add { } remove { } }
        public void SendFrame(ReadOnlySpan<byte> encoded, uint ts)
        {
            int n = _builder.Build(_seq++, ts, encoded, false, _slot);
            _sock.SendTo(_slot.AsSpan(0, n), SocketFlags.None, _to);
            _packets++;
        }
        public Task SetVolumeAsync(double linear, CancellationToken ct = default) => Task.CompletedTask;
        public ReceiverStats GetStats() => new() { Connected = true, PacketsSent = _packets };
        public ValueTask DisposeAsync() { _sock.Dispose(); _builder.Dispose(); return ValueTask.CompletedTask; }
    }

    public static async Task<int> RunAsync(string[] args)
    {
        string spec = "any"; double seconds = 180, cycle = 20, volume = 0.08, sample = 10; bool fake = false, assertMode = false; int rooms = 1;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--seconds" when i + 1 < args.Length: seconds = double.Parse(args[++i], Inv); break;
                case "--cycle" when i + 1 < args.Length: cycle = double.Parse(args[++i], Inv); break;
                case "--volume" when i + 1 < args.Length: volume = PlayCommand.NormalizeVolume(double.Parse(args[++i], Inv)); break;
                case "--sample" when i + 1 < args.Length: sample = double.Parse(args[++i], Inv); break;
                case "--rooms" when i + 1 < args.Length: rooms = int.Parse(args[++i], Inv); break;
                case "--fake": fake = true; break;
                case "--assert": assertMode = true; break; // forced GC before each sample + pass/fail thresholds on the trend (exit code 4)
                default:
                    if (!args[i].StartsWith('-')) spec = args[i];
                    else { Console.Error.WriteLine("Unknown option '" + args[i] + "'."); return 1; }
                    break;
            }
        }
        if (volume > 0.2) { Console.Error.WriteLine("Refusing to soak louder than 20 %."); return 1; }

        var devices = new List<AirPlayDevice>();
        Socket? sinkSock = null; long sinkPackets = 0; IPEndPoint? sink = null;
        if (fake)
        {
            sinkSock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            sinkSock.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            sink = (IPEndPoint)sinkSock.LocalEndPoint!;
            var sock = sinkSock;
            var buf = new byte[2048];
            _ = Task.Run(() => { try { while (true) { sock.Receive(buf); Interlocked.Increment(ref sinkPackets); } } catch { } });
            for (int r = 0; r < rooms; r++)
                devices.Add(AirPlayDevice.FromTxt("Soak room " + r, null, 7000, new[] { IPAddress.Loopback }, new Dictionary<string, string> { ["deviceid"] = "soak-" + r }));
        }
        else
        {
            using var discovery = new MdnsDeviceDiscovery();
            var found = (await discovery.DiscoverAsync(TimeSpan.FromSeconds(5))).Where(d => d.IsAirPlay2Audio && d.SupportsTransientPairing).ToList();
            var dev = found.FirstOrDefault(d => spec == "any" || d.Name.Contains(spec, StringComparison.OrdinalIgnoreCase));
            if (dev == null) { Console.Error.WriteLine("No matching AirPlay 2 device."); return 2; }
            devices.Add(dev);
        }
        Console.WriteLine($"Soak ({(fake ? "fake loopback receivers x" + rooms : "real receiver, name hidden")}): {seconds:0}s total, cycles of {cycle:0}s, volume {volume:P0}, sample every {sample:0}s");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        var proc = Process.GetCurrentProcess();
        var samples = new List<Sample>();
        var lastCpu = proc.TotalProcessorTime; var lastWall = Stopwatch.StartNew();
        var overall = Stopwatch.StartNew();

        var sampler = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(sample), cts.Token); } catch (OperationCanceledException) { break; }
                if (assertMode) { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); } // deterministic series: deferred finalization is not a leak
                proc.Refresh();
                var cpu = proc.TotalProcessorTime; double wall = lastWall.Elapsed.TotalSeconds; lastWall.Restart();
                double core = (cpu - lastCpu).TotalSeconds / wall * 100; lastCpu = cpu; // percent of ONE core
                var s = new Sample(overall.Elapsed.TotalSeconds, proc.WorkingSet64 / 1048576.0, proc.PrivateMemorySize64 / 1048576.0,
                    GC.GetTotalMemory(false) / 1048576.0, proc.Threads.Count, proc.HandleCount, core);
                lock (samples) samples.Add(s);
                Console.WriteLine($"t={s.T,5:0}s  WS {s.WorkingSetMb,6:0.0} MB  private {s.PrivateMb,6:0.0} MB  managed {s.ManagedMb,6:0.0} MB  threads {s.Threads,3}  handles {s.Handles,4}  cpu {s.CorePct,5:0.00} % of one core");
            }
        });

        ReceiverLinkFactory? linkFactory = fake ? (d, o, log, ct) => Task.FromResult<IReceiverLink>(new LoopbackLink(sink!)) : null;
        await using var svc = new ReceiverService(sourceFactory: ReceiverService.DefaultSourceFactory, linkFactory: linkFactory);
        await svc.ConfigureAsync(new AudioOptions(ToneSource.SourceId, 2.0, SilenceMode.KeepStreaming, 30));
        int cycles = 0, failures = 0;
        while (!cts.IsCancellationRequested)
        {
            cycles++;
            try
            {
                foreach (var d in devices) await svc.ConnectAsync(d, volume, 0, cts.Token);
                try { await Task.Delay(TimeSpan.FromSeconds(cycle), cts.Token); } catch (OperationCanceledException) { }
                var st = svc.GetStatus();
                Console.WriteLine($"cycle {cycles}: " + string.Join(", ", st.Select(s => $"{s.State} packets {s.Stats.PacketsSent} rtx {s.Stats.RetransmitRequests} reconnects {s.Stats.Reconnects}")));
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { failures++; Console.WriteLine($"cycle {cycles}: FAILED {ex.Message}"); }
            finally { foreach (var d in devices) { try { await svc.DisconnectAsync(StreamGroup.KeyOf(d)); } catch { } } }
            if (!cts.IsCancellationRequested) { try { await Task.Delay(fake ? 200 : 1500, cts.Token); } catch (OperationCanceledException) { } }
        }
        cts.Cancel();
        await sampler;
        sinkSock?.Dispose();

        Sample[] all; lock (samples) all = samples.ToArray();
        Console.WriteLine();
        Console.WriteLine($"cycles {cycles}, failed cycles {failures}" + (fake ? $", packets received by the sink {Interlocked.Read(ref sinkPackets):N0}" : ""));
        if (all.Length >= 3)
        {
            var a = all[1]; var b = all[^1];
            Console.WriteLine($"working set {a.WorkingSetMb:0.0} -> {b.WorkingSetMb:0.0} MB, private {a.PrivateMb:0.0} -> {b.PrivateMb:0.0} MB, managed {a.ManagedMb:0.0} -> {b.ManagedMb:0.0} MB");
            Console.WriteLine($"threads {a.Threads} -> {b.Threads}, handles {a.Handles} -> {b.Handles}");
            Console.WriteLine($"cpu avg {all.Skip(1).Average(s => s.CorePct):0.00} % of one core, max {all.Skip(1).Max(s => s.CorePct):0.00} %");
        }
        if (assertMode)
        {
            if (all.Length < 6) { Console.WriteLine("ASSERT: too few samples (run at least 6 sample intervals)"); return 4; }
            var warm = all.Skip(2).Take(Math.Max(1, all.Length / 5)).ToArray();        // after warm-up (JIT, pools)
            var tail = all.TakeLast(Math.Max(1, all.Length / 5)).ToArray();
            double dPriv = tail.Average(s => s.PrivateMb) - warm.Average(s => s.PrivateMb), dMan = tail.Average(s => s.ManagedMb) - warm.Average(s => s.ManagedMb);
            double dHandles = tail.Average(s => (double)s.Handles) - warm.Average(s => (double)s.Handles), dThreads = tail.Average(s => (double)s.Threads) - warm.Average(s => (double)s.Threads);
            Console.WriteLine($"ASSERT growth after warm-up: private {dPriv:+0.0;-0.0} MB, managed {dMan:+0.0;-0.0} MB, handles {dHandles:+0;-0}, threads {dThreads:+0;-0}");
            var bad = new List<string>();
            if (dPriv > 12) bad.Add("private memory");
            if (dMan > 6) bad.Add("managed heap");
            if (dHandles > 25) bad.Add("handles");
            if (dThreads > 6) bad.Add("threads");
            if (failures > 0) bad.Add("failed cycles");
            Console.WriteLine(bad.Count == 0 ? "ASSERT: PASS" : "ASSERT: FAIL (" + string.Join(", ", bad) + ")");
            return bad.Count == 0 ? 0 : 4;
        }
        return failures == 0 ? 0 : 3;
    }

    record Sample(double T, double WorkingSetMb, double PrivateMb, double ManagedMb, int Threads, int Handles, double CorePct);
}
