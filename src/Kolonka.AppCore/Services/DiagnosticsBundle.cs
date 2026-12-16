using System.Text;
using System.Text.Json;
using Kolonka.AppCore.Settings;

namespace Kolonka.AppCore.Services;

/// <summary>
/// Builds the text the "Copy diagnostics" button puts on the clipboard: version, OS, resource counters, health history, settings and the last log
/// lines. Everything that identifies the network or the user (IP/MAC addresses, speaker names, user name, profile paths) is redacted. Nothing is sent anywhere.
/// </summary>
public static class DiagnosticsBundle
{
    public static string Build(string version, AppSettings settings, IEnumerable<string> deviceNames, string logText, IEnumerable<string> verboseLines,
        ProcessSnapshot now, IReadOnlyList<ProcessSnapshot> history, string? engineSummary)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Kolonka diagnostics");
        sb.AppendLine($"version: {version}");
        sb.AppendLine($"time: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"os: {System.Runtime.InteropServices.RuntimeInformation.OSDescription} ({System.Runtime.InteropServices.RuntimeInformation.OSArchitecture})");
        sb.AppendLine($"runtime: .NET {Environment.Version}, {(System.Runtime.GCSettings.IsServerGC ? "server" : "workstation")} GC, {Environment.ProcessorCount} cpus");
        sb.AppendLine($"now: {now}");
        if (!string.IsNullOrEmpty(engineSummary)) sb.AppendLine($"engine: {engineSummary}");
        sb.AppendLine();
        sb.AppendLine("resource history (oldest first, one per health interval):");
        foreach (var h in history.TakeLast(24)) sb.AppendLine("  " + h);
        sb.AppendLine();
        sb.AppendLine("settings:");
        sb.AppendLine(JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true, Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } }));
        sb.AppendLine();
        sb.AppendLine("log:");
        sb.AppendLine(logText);
        sb.AppendLine();
        sb.AppendLine("recent protocol trace (verbose):");
        foreach (var l in verboseLines.TakeLast(60)) sb.AppendLine(l);
        return Redact(sb.ToString(), deviceNames);
    }

    public static string Redact(string text, IEnumerable<string> deviceNames)
    {
        text = LogRedactor.Redact(text, deviceNames);
        try
        {
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(profile))
            {
                text = text.Replace(profile, "<profile>", StringComparison.OrdinalIgnoreCase)
                           .Replace(profile.Replace("\\", "\\\\"), "<profile>", StringComparison.OrdinalIgnoreCase);
            }
            var user = Environment.UserName;
            if (user.Length >= 3) text = text.Replace(user, "<user>", StringComparison.OrdinalIgnoreCase);
        }
        catch { }
        return text;
    }
}
