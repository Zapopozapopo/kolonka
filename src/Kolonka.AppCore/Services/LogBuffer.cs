namespace Kolonka.AppCore.Services;

/// <summary>
/// Keeps the last N log lines for the in-app log viewer and forwards them to the rolling file.
/// Chatty protocol/trace lines (RTSP request/response echo, 2 s feedback polls, 5 s level meter...) are "verbose": they only go to a small
/// side ring (and to the file when <see cref="VerboseToFile"/> is on). When an error-looking line arrives the last few verbose lines are written
/// to the file as context, so a failed connect still leaves its handshake trace without logging ~2 lines/s forever.
/// </summary>
public sealed class LogBuffer
{
    private readonly object _gate = new();
    private readonly Queue<string> _lines = new();
    private readonly Queue<string> _verbose = new();
    private readonly int _capacity;
    private readonly Func<DateTime> _now;
    private long _lastContextDump;

    public const int VerboseCapacity = 200;
    public const int ContextLines = 25;

    public event Action<string>? LineAdded;

    /// <summary>Optional rolling file the lines are also written to.</summary>
    public RollingFileLog? Sink { get; set; }

    /// <summary>Also write verbose lines to the file (debugging only; the rate limiter still applies).</summary>
    public bool VerboseToFile { get; set; } = Environment.GetEnvironmentVariable("KOLONKA_VERBOSE_LOG") == "1";

    public LogBuffer(int capacity = 500, Func<DateTime>? now = null)
    {
        _capacity = Math.Max(1, capacity);
        _now = now ?? (() => DateTime.Now);
    }

    private static readonly string[] VerbosePrefixes =
    {
        "> ", "< ", "feedback body", "timing request", "capture level", "pair-setup M", "SETUP#", "local udp", "event channel",
        "RECORD ok", "FLUSH ->", "SET_PARAMETER", "retransmit",
    };

    public static bool IsVerbose(string message)
    {
        foreach (var p in VerbosePrefixes) if (message.StartsWith(p, StringComparison.Ordinal)) return true;
        return false;
    }

    private static bool LooksLikeProblem(string m) =>
        !m.StartsWith("health:", StringComparison.Ordinal) && (
        m.Contains("failed", StringComparison.OrdinalIgnoreCase) || m.Contains("error", StringComparison.OrdinalIgnoreCase)
        || m.Contains("Reconnecting", StringComparison.Ordinal) || m.Contains("exception", StringComparison.OrdinalIgnoreCase));

    public void Add(string message)
    {
        var line = $"{_now():HH:mm:ss.fff}  {message}";
        if (IsVerbose(message))
        {
            lock (_gate)
            {
                _verbose.Enqueue(line);
                while (_verbose.Count > VerboseCapacity) _verbose.Dequeue();
            }
            if (VerboseToFile) { try { Sink?.Write(message); } catch { } }
            return;
        }
        string[]? context = null;
        lock (_gate)
        {
            _lines.Enqueue(line);
            while (_lines.Count > _capacity) _lines.Dequeue();
            if (Sink != null && _verbose.Count > 0 && !VerboseToFile && LooksLikeProblem(message))
            {
                long t = Environment.TickCount64;
                if (t - _lastContextDump > 10_000) { _lastContextDump = t; context = _verbose.TakeLast(ContextLines).ToArray(); }
            }
        }
        try
        {
            if (context != null) foreach (var c in context) Sink!.Write("  | " + c);
            Sink?.Write(message);
        }
        catch { }
        try { LineAdded?.Invoke(line); } catch { /* logging must never throw into the caller (often a background thread) */ }
    }

    public IReadOnlyList<string> Snapshot() { lock (_gate) return _lines.ToArray(); }
    public IReadOnlyList<string> VerboseSnapshot() { lock (_gate) return _verbose.ToArray(); }

    public string ToText()
    {
        lock (_gate) return string.Join(Environment.NewLine, _lines);
    }

    public void Clear() { lock (_gate) _lines.Clear(); }
}
