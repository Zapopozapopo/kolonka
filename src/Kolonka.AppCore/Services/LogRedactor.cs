using System.Text.RegularExpressions;

namespace Kolonka.AppCore.Services;

/// <summary>
/// Removes what identifies the user's network from log text before it is pasted into an issue: IPv4/IPv6 addresses, MAC addresses and
/// receiver names (replaced by "Speaker 1", "Speaker 2", ... in a stable order).
/// </summary>
public static class LogRedactor
{
    static readonly Regex Mac = new(@"\b[0-9A-Fa-f]{2}(?:[:-][0-9A-Fa-f]{2}){5}\b", RegexOptions.Compiled);
    static readonly Regex Ipv4 = new(@"\b(?:\d{1,3}\.){3}\d{1,3}\b", RegexOptions.Compiled);
    static readonly Regex Ipv6 = new(@"(?<![0-9A-Za-z:])(?:(?:[0-9A-Fa-f]{1,4}:){7}[0-9A-Fa-f]{1,4}|(?:[0-9A-Fa-f]{1,4}:)*:(?:[0-9A-Fa-f]{1,4}(?::[0-9A-Fa-f]{1,4})*)?)(?:%\d+)?(?![0-9A-Za-z:])", RegexOptions.Compiled);

    public static string Redact(string text, IEnumerable<string>? deviceNames = null)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var names = (deviceNames ?? Array.Empty<string>()).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var label = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < names.Count; i++) label[names[i]] = $"Speaker {i + 1}";
        // longest first so "Kitchen HomePod" is not half-replaced by "Kitchen"
        foreach (var n in names.OrderByDescending(n => n.Length))
        {
            // the mDNS host name of a speaker is usually its name with '-' for spaces
            text = Regex.Replace(text, Regex.Escape(n), label[n], RegexOptions.IgnoreCase);
            var dashed = n.Replace(' ', '-');
            if (dashed != n) text = Regex.Replace(text, Regex.Escape(dashed), label[n], RegexOptions.IgnoreCase);
        }
        text = Mac.Replace(text, "<mac>");
        text = Ipv4.Replace(text, "<ip>");
        text = Ipv6.Replace(text, "<ip6>");
        return text;
    }
}
