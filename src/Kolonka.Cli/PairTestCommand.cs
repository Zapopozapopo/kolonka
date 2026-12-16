using Kolonka.Core;
using Kolonka.Core.Discovery;
using Kolonka.Core.Pairing;
using Kolonka.Core.Protocol;

namespace Kolonka.Cli;

internal static class PairTestCommand
{
    public static async Task<int> RunAsync(string[] args)
    {
        string? name = null; bool verbose = false; double timeout = 5;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "-v" || args[i] == "--verbose") verbose = true;
            else if (args[i] == "--timeout" && i + 1 < args.Length && double.TryParse(args[++i], out var t)) timeout = t;
            else if (!args[i].StartsWith('-')) name = args[i];
        }

        using var discovery = new MdnsDeviceDiscovery();
        Console.WriteLine("Discovering...");
        var all = await discovery.DiscoverAsync(TimeSpan.FromSeconds(timeout));
        var cands = all.Where(d => d.IsAirPlay2Audio && d.SupportsTransientPairing
            && (name == null || name == "any" || d.Name.Contains(name, StringComparison.OrdinalIgnoreCase) || d.Model == name)).ToList();
        if (cands.Count == 0) { Console.Error.WriteLine("No matching AirPlay 2 device with transient pairing found."); return 2; }
        var dev = cands[0];
        Console.WriteLine($"Using device: model {dev.Model}, osvers {dev.OsVersion} (name/address hidden)");

        // Log lines only carry method/status/length, no addresses or key material.
        Action<string> log = s => { if (verbose) Console.WriteLine("  [log] " + s); };
        try
        {
            using var session = await AirPlay2Session.ConnectAsync(dev, log);
            Console.WriteLine("pair-setup (transient, SRP-3072/SHA-512, PIN fixed): OK");
            Console.WriteLine("Encrypted control channel (ChaCha20-Poly1305 HAP framing): established, encrypted GET /info answered");
            Console.WriteLine($"Shared secret: {session.Keys.SharedSecret.Length} bytes (not shown)");
            Console.WriteLine();
            Console.WriteLine("/info reported by receiver:");
            var d = session.Info;
            string S(string k) => d.TryGetValue(k, out var v) ? (v is byte[] b ? $"<{b.Length} bytes>" : v?.ToString() ?? "") : "-";
            Console.WriteLine($"  model {S("model")}  sourceVersion {S("sourceVersion")}  protocolVersion {S("protocolVersion")}  osBuildVersion {S("osBuildVersion")}");
            Console.WriteLine($"  features {S("features")}  statusFlags {S("statusFlags")}  keepAliveLowPower {S("keepAliveLowPower")}");
            if (d.TryGetValue("audioFormats", out var af) && af is List<object?> afl)
                Console.WriteLine($"  audioFormats: {afl.Count} entries");
            if (d.TryGetValue("audioLatencies", out var al) && al is List<object?> all2)
                Console.WriteLine($"  audioLatencies: {all2.Count} entries");
            Console.WriteLine("  keys: " + string.Join(", ", d.Keys.OrderBy(k => k, StringComparer.Ordinal)));
            if (verbose)
            {
                var red = new Dictionary<string, object?>(d);
                foreach (var k in new[] { "name", "deviceID", "macAddress", "pi", "psi", "senderAddress", "pk" }) if (red.ContainsKey(k)) red[k] = "<redacted>";
                Console.WriteLine(Plist.Dump(red, 2));
            }
            Console.WriteLine();
            Console.WriteLine("RESULT: SUCCESS");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"RESULT: FAILED: {ex.GetType().Name}: {ex.Message}");
            return 3;
        }
    }
}
