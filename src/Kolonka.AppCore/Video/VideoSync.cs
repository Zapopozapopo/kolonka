using System.Diagnostics;
using System.Globalization;
using Microsoft.Win32;

namespace Kolonka.AppCore.Video;

public enum PlayerKind { Vlc, Mpv }

public sealed record PlayerInfo(PlayerKind Kind, string Path);

/// <summary>Estimate of everything between "the PC plays a sample" and "the HomePod plays it", see docs/LATENCY.md section 1.</summary>
public static class LatencyBudget
{
    /// <summary>WASAPI event-driven capture (~10 ms) + frame assembly (8 ms) + network (~5 ms) + the receiver's render latency (the HomePod reports 70 ms). Estimate, not measured acoustically.</summary>
    public const double SystemLatencyMs = 93;

    /// <summary>How long the picture must wait so it lines up with the sound: playout delay + system latency + the user's trim.</summary>
    public static double TotalDelayMs(double playoutSeconds, double trimMs) => Math.Max(0, playoutSeconds * 1000.0 + SystemLatencyMs + trimMs);
}

/// <summary>Builds the player command lines. The sign convention was checked against the players' documentation, not on a screen (see docs/LATENCY.md).</summary>
public static class VideoCommand
{
    /// <summary>
    /// VLC: <c>--audio-desync=&lt;ms&gt;</c>, positive delays the audio, so a NEGATIVE value plays the audio earlier = the picture waits.
    /// mpv: <c>--audio-delay=&lt;seconds&gt;</c>, positive delays the audio, negative delays the video.
    /// </summary>
    public static IReadOnlyList<string> Arguments(PlayerKind kind, string target, double delayMs)
    {
        var inv = CultureInfo.InvariantCulture;
        double ms = Math.Round(Math.Max(0, delayMs));
        return kind switch
        {
            PlayerKind.Vlc => new[] { "--audio-desync=" + (-ms).ToString("0", inv), target },
            PlayerKind.Mpv => new[] { "--audio-delay=" + (-ms / 1000.0).ToString("0.###", inv), target },
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
    }

    /// <summary>Printable command line (arguments with spaces are quoted).</summary>
    public static string Format(string exe, IEnumerable<string> args) =>
        Quote(exe) + " " + string.Join(" ", args.Select(Quote));

    static string Quote(string s) => s.Contains(' ') || s.Contains('"') ? "\"" + s.Replace("\"", "\\\"") + "\"" : s;

    public static bool IsUrl(string s) => Uri.TryCreate(s, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps);
}

public static class PlayerLocator
{
    public static IEnumerable<string> Candidates(PlayerKind kind, Func<string, string?> env, Func<PlayerKind, string?>? registry = null)
    {
        string? pf = env("ProgramFiles"), pf86 = env("ProgramFiles(x86)"), local = env("LOCALAPPDATA");
        if (kind == PlayerKind.Vlc)
        {
            if (registry?.Invoke(kind) is { } r) yield return r;
            if (pf != null) yield return Path.Combine(pf, "VideoLAN", "VLC", "vlc.exe");
            if (pf86 != null) yield return Path.Combine(pf86, "VideoLAN", "VLC", "vlc.exe");
        }
        else
        {
            foreach (var dir in (env("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) yield return Path.Combine(dir, "mpv.exe");
            if (local != null) yield return Path.Combine(local, "Microsoft", "WinGet", "Links", "mpv.exe");
            if (pf != null) yield return Path.Combine(pf, "mpv", "mpv.exe");
        }
    }

    /// <param name="preferred">"auto", "vlc" or "mpv".</param>
    /// <param name="customPath">User-chosen executable; wins when it exists (kind guessed from the file name).</param>
    public static PlayerInfo? Find(string preferred, string? customPath, Func<string, bool> exists, Func<string, string?> env, Func<PlayerKind, string?>? registry = null)
    {
        if (!string.IsNullOrWhiteSpace(customPath) && exists(customPath))
            return new PlayerInfo(System.IO.Path.GetFileName(customPath).Contains("mpv", StringComparison.OrdinalIgnoreCase) ? PlayerKind.Mpv : PlayerKind.Vlc, customPath);
        IEnumerable<PlayerKind> order = preferred?.ToLowerInvariant() switch
        {
            "vlc" => new[] { PlayerKind.Vlc },
            "mpv" => new[] { PlayerKind.Mpv },
            _ => new[] { PlayerKind.Vlc, PlayerKind.Mpv },
        };
        foreach (var k in order)
            foreach (var c in Candidates(k, env, registry))
                if (exists(c)) return new PlayerInfo(k, c);
        return null;
    }

    public static PlayerInfo? FindOnThisPC(string preferred, string? customPath) =>
        Find(preferred, customPath, File.Exists, n => Environment.GetEnvironmentVariable(n), k =>
        {
            if (k != PlayerKind.Vlc || !OperatingSystem.IsWindows()) return null;
            foreach (var hive in new[] { Registry.LocalMachine, Registry.CurrentUser })
                try { using var key = hive.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\vlc.exe"); if (key?.GetValue(null) is string s) return s; } catch { }
            return null;
        });

    /// <summary>Shown when no player was found. Nothing is installed automatically.</summary>
    public static string InstallHint(string preferred) => preferred?.ToLowerInvariant() == "mpv"
        ? "mpv was not found. Install it yourself (for example `winget search mpv`, plus yt-dlp for web links) or pick VLC."
        : "No video player found. Install VLC (`winget install VideoLAN.VLC`) or mpv, then try again.";
}

public interface IVideoLauncher
{
    PlayerInfo? FindPlayer(string preferred, string? customPath);
    /// <summary>Starts the player; returns the printable command line.</summary>
    string Launch(PlayerInfo player, string target, double delayMs);
    /// <summary>Writes the generated flash+beep clip and returns its path.</summary>
    string CreateTestClip();
}

public sealed class ProcessVideoLauncher : IVideoLauncher
{
    public PlayerInfo? FindPlayer(string preferred, string? customPath) => PlayerLocator.FindOnThisPC(preferred, customPath);

    public string Launch(PlayerInfo player, string target, double delayMs)
    {
        var args = VideoCommand.Arguments(player.Kind, target, delayMs);
        var psi = new ProcessStartInfo(player.Path) { UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        Process.Start(psi)?.Dispose();
        return VideoCommand.Format(player.Path, args);
    }

    public string CreateTestClip()
    {
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "kolonka-sync-test.avi");
        // Fixed name, deterministic content: reuse it (a player may still hold it open, and rewriting 9 MB per click is wasteful).
        try { if (File.Exists(path) && new FileInfo(path).Length > 100_000) return path; } catch { }
        SyncTestClip.Write(path);
        return path;
    }
}
