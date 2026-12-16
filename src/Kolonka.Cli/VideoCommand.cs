using System.Globalization;
using Kolonka.AppCore.Settings;
using Kolonka.AppCore.Video;

namespace Kolonka.Cli;

/// <summary>
/// `kolonka video &lt;url|file|--test&gt; [--player vlc|mpv|auto] [--latency s] [--trim ms] [--dry-run]`: starts a player with the picture delayed by
/// the playout delay + system latency + trim, and prints the exact command line. Defaults come from the tray app's settings.json.
/// </summary>
internal static class VideoSyncCommand
{
    public static int Run(string[] args)
    {
        var s = new JsonSettingsStore(Path.Combine(JsonSettingsStore.DefaultDirectory(), "settings.json")).Load();
        string? target = null, player = s.VideoPlayer; double latency = s.LatencySeconds, trim = s.VideoTrimMs; bool test = false, dry = false;
        var inv = CultureInfo.InvariantCulture;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--player" when i + 1 < args.Length: player = args[++i]; break;
                case "--latency" when i + 1 < args.Length: latency = double.Parse(args[++i], inv); break;
                case "--trim" when i + 1 < args.Length: trim = double.Parse(args[++i], inv); break;
                case "--test": test = true; break;
                case "--dry-run": dry = true; break;
                default:
                    if (args[i].StartsWith("--")) { Console.Error.WriteLine($"Unknown option '{args[i]}'."); return 1; }
                    target = args[i]; break;
            }
        }
        if (!test && target == null) { Console.Error.WriteLine("Give a video URL or file, or --test."); return 1; }
        var launcher = new ProcessVideoLauncher();
        var info = launcher.FindPlayer(player, s.VideoPlayerPath);
        double delay = LatencyBudget.TotalDelayMs(latency, trim);
        Console.WriteLine($"picture delay {delay:0} ms = playout {latency * 1000:0} + system estimate {LatencyBudget.SystemLatencyMs:0} + trim {trim:+0;-0;0}");
        if (info == null) { Console.Error.WriteLine(PlayerLocator.InstallHint(player)); return 2; }
        if (test) target = launcher.CreateTestClip();
        else if (!VideoCommand.IsUrl(target!) && !File.Exists(target!)) { Console.Error.WriteLine("Not a web link and not an existing file."); return 1; }
        if (dry) { Console.WriteLine(VideoCommand.Format(info.Path, VideoCommand.Arguments(info.Kind, target!, delay))); return 0; }
        Console.WriteLine(launcher.Launch(info, target!, delay));
        return 0;
    }
}
