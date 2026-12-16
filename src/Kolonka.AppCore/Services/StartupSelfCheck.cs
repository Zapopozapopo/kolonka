using System.Text;

namespace Kolonka.AppCore.Services;

/// <summary>Result of <see cref="StartupSelfCheck.Run"/>: info <see cref="Lines"/> for the log, user-facing <see cref="Problems"/> for a notification.</summary>
public sealed record SelfCheckResult(IReadOnlyList<string> Lines, IReadOnlyList<string> Problems);

/// <summary>Start-up checks: can we write settings and logs, is there disk space left. Never throws.</summary>
public static class StartupSelfCheck
{
    public const long MinFreeBytes = 50L * 1024 * 1024;

    public static SelfCheckResult Run(string dataDir)
    {
        var lines = new List<string>(); var problems = new List<string>();
        try
        {
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(Path.Combine(dataDir, "logs"));
        }
        catch (Exception ex) { problems.Add("Kolonka cannot create its data folder; settings will not be saved and there will be no log file."); lines.Add("data folder not creatable: " + ex.Message); return new(lines, problems); }

        foreach (var sub in new[] { "", "logs" })
        {
            var dir = Path.Combine(dataDir, sub);
            var probe = Path.Combine(dir, ".write-test-" + Environment.ProcessId);
            try { File.WriteAllText(probe, "x", Encoding.ASCII); File.Delete(probe); lines.Add($"{(sub == "" ? "data" : sub)} folder is writable"); }
            catch (Exception ex)
            {
                lines.Add($"{(sub == "" ? "data" : sub)} folder is NOT writable: {ex.Message}");
                problems.Add(sub == "" ? "The settings folder is read-only: changes will not be saved." : "The log folder is read-only: no log file will be written.");
            }
        }
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(dataDir));
            if (root != null)
            {
                long free = new DriveInfo(root).AvailableFreeSpace;
                lines.Add($"free disk space: {free / 1048576} MB");
                if (free < MinFreeBytes) problems.Add("The disk is almost full; Kolonka may not be able to save settings or logs.");
            }
        }
        catch { }
        return new(lines, problems);
    }
}

/// <summary>Local-only crash report: a text file next to the log (no telemetry). At most 5 are kept.</summary>
public static class CrashReport
{
    public const int Keep = 5;

    public static string? Write(string logDir, string description, IEnumerable<ProcessSnapshot>? history)
    {
        try
        {
            Directory.CreateDirectory(logDir);
            var path = Path.Combine(logDir, $"crash-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
            var sb = new StringBuilder();
            sb.AppendLine("Kolonka crash report (stays on this PC)");
            sb.AppendLine($"time: {DateTime.Now:O}");
            sb.AppendLine($"os: {System.Runtime.InteropServices.RuntimeInformation.OSDescription}; .NET {Environment.Version}");
            try { sb.AppendLine("process: " + ProcessMetrics.Capture()); } catch { }
            sb.AppendLine(); sb.AppendLine(description);
            if (history != null) { sb.AppendLine(); sb.AppendLine("recent health snapshots:"); foreach (var h in history.TakeLast(12)) sb.AppendLine("  " + h); }
            var text = sb.ToString();
            File.WriteAllText(path, text.Length > 64_000 ? text[..64_000] : text);
            foreach (var old in new DirectoryInfo(logDir).GetFiles("crash-*.txt").OrderByDescending(f => f.Name, StringComparer.Ordinal).Skip(Keep))
                try { old.Delete(); } catch { }
            return path;
        }
        catch { return null; }
    }
}
