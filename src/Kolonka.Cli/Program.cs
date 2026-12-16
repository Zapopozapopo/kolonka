using Kolonka.Cli;
using Kolonka.Core.Discovery;

if (args.Length == 0 || args[0] is "-h" or "--help")
{
    Console.WriteLine("Usage: kolonka list [--timeout <seconds>] [--all] [--no-addr]");
    Console.WriteLine("       kolonka devices");
    Console.WriteLine("       kolonka capture [--seconds N] [--out file.wav] [--device <id|name>] [--no-meter]");
    Console.WriteLine("       kolonka pair-test [name|any] [-v]");
    Console.WriteLine("       kolonka play [name|any|all] [--device a[,b]]... [--tone|--loopback] [--volume 0..1 | name=0.2] [--offset name=+30ms] [--master 0..1] [--seconds N] [--latency s] [-v]");
    Console.WriteLine("       kolonka soak [name|any] [--fake] [--rooms N] [--seconds N] [--cycle N] [--volume 0.08] [--sample N]   (leak/CPU soak of the app engine)");
    Console.WriteLine("       kolonka bench [iterations]   (CPU micro-benchmarks of the send path)");
    Console.WriteLine("       kolonka latency-sweep [name|any] [--fake] [--latencies 2,1,0.5] [--seconds 60] [--volume 0.1] [--source tone|loopback [--quiet-playback]] [--csv f] [--timer] [--thread] [--gc] [--all-tunings] [--no-mmcss] [--none] [--poll-capture] [--stress N]   (playout-delay stability sweep)");
    Console.WriteLine("       kolonka video <url|file|--test> [--player vlc|mpv|auto] [--latency s] [--trim ms] [--dry-run]   (play a video with the picture delayed to match the sound)");
    Console.WriteLine("  list     discover AirPlay receivers (_airplay._tcp) and print their capabilities");
    Console.WriteLine("  --all    also show devices that are not AirPlay 2 audio receivers");
    Console.WriteLine("  --no-addr  hide IP addresses and device names (safe to paste)");
    Console.WriteLine("  devices  list local render devices (loopback capture targets)");
    Console.WriteLine("  capture  loopback-capture system audio as 44.1 kHz/16-bit/stereo, show a level meter, optionally write a WAV");
    return args.Length == 0 ? 1 : 0;
}

if (args[0] == "devices") return CaptureCommand.ListDevices();
if (args[0] == "pair-test") return await PairTestCommand.RunAsync(args[1..]);
if (args[0] == "play") return await PlayCommand.RunAsync(args[1..]);
if (args[0] == "soak") return await SoakCommand.RunAsync(args[1..]);
if (args[0] == "video") return VideoSyncCommand.Run(args[1..]);
if (args[0] == "bench") return BenchCommand.Run(args[1..]);
if (args[0] == "latency-sweep") return await LatencySweepCommand.RunAsync(args[1..]);
if (args[0] == "capture") return await CaptureCommand.RunAsync(args[1..]);
if (args[0] != "list") { Console.Error.WriteLine($"Unknown command '{args[0]}'."); return 1; }

double seconds = 5;
bool all = false, hide = false;
for (int i = 1; i < args.Length; i++)
{
    if (args[i] == "--timeout" && i + 1 < args.Length && double.TryParse(args[++i], out var s)) seconds = s;
    else if (args[i] == "--all") all = true;
    else if (args[i] == "--no-addr") hide = true;
}

using var discovery = new MdnsDeviceDiscovery();
Console.WriteLine($"Browsing _airplay._tcp for {seconds:0.#}s...");
var devices = await discovery.DiscoverAsync(TimeSpan.FromSeconds(seconds));
var shown = devices.Where(d => all || d.IsAirPlay2Audio).ToList();
if (shown.Count == 0) { Console.WriteLine($"No devices found ({devices.Count} total)."); return 2; }

static string YN(bool b) => b ? "yes" : "no";
int n = 0;
foreach (var d in shown)
{
    n++;
    Console.WriteLine();
    Console.WriteLine(hide ? $"Device {n}" : d.Name);
    var addr = hide ? "(hidden)" : $"{d.PreferredAddress}:{d.Port}";
    Console.WriteLine($"  address     : {addr}  (v4: {d.IPv4Addresses.Count}, v6: {d.IPv6Addresses.Count})");
    Console.WriteLine($"  model       : {d.Model}   srcvers {d.SourceVersion}   osvers {d.OsVersion}");
    Console.WriteLine($"  features    : 0x{d.Features:X16}   flags 0x{d.Flags:X}   acl {d.AccessControl?.ToString() ?? "-"}");
    Console.WriteLine($"  audio       : {YN(d.SupportsAudio)}   buffered {YN(d.SupportsBufferedAudio)}   PTP {YN(d.SupportsPtp)}");
    Console.WriteLine($"  pairing     : transient {YN(d.SupportsTransientPairing)}   homekit {YN(d.SupportsHomeKitPairing)}   system {YN(d.SupportsSystemPairing)}");
    Console.WriteLine($"  restrictions: PIN {YN(d.RequiresPin)}   password {YN(d.RequiresPassword)}   access-control {YN(d.HasAccessControl)}");
    Console.WriteLine($"  AirPlay2 audio: {YN(d.IsAirPlay2Audio)}   no-interaction streaming: {YN(d.CanStreamWithoutInteraction)}");
}
return 0;
