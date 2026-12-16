using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Kolonka.AppCore.Services;

/// <summary>Point-in-time resource counters of this process.</summary>
public sealed record ProcessSnapshot(
    TimeSpan Uptime, double WorkingSetMb, double PrivateMb, int Handles, int Threads, int GdiObjects, int UserObjects,
    double ManagedHeapMb, double GcCommittedMb, int Gen0, int Gen1, int Gen2, double GcPauseMs, double CpuSeconds)
{
    public override string ToString()
    {
        var c = CultureInfo.InvariantCulture;
        return string.Create(c, $"up {FormatUptime(Uptime)} | ws {WorkingSetMb:0} MB private {PrivateMb:0} MB heap {ManagedHeapMb:0} MB (committed {GcCommittedMb:0}) | handles {Handles} threads {Threads} gdi {GdiObjects} user {UserObjects} | gc {Gen0}/{Gen1}/{Gen2} pause {GcPauseMs:0} ms | cpu {CpuSeconds:0.0} s");
    }

    public static string FormatUptime(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours}h{t.Minutes:00}m" : $"{t.Minutes}m{t.Seconds:00}s";
}

public static class ProcessMetrics
{
    [DllImport("user32.dll")] private static extern uint GetGuiResources(IntPtr hProcess, uint flags);

    public static ProcessSnapshot Capture()
    {
        using var p = Process.GetCurrentProcess();
        int gdi = 0, usr = 0;
        if (OperatingSystem.IsWindows())
        {
            try { gdi = (int)GetGuiResources(p.Handle, 0); usr = (int)GetGuiResources(p.Handle, 1); } catch { }
        }
        var gcInfo = GC.GetGCMemoryInfo();
        return new ProcessSnapshot(
            DateTime.Now - p.StartTime, p.WorkingSet64 / 1048576.0, p.PrivateMemorySize64 / 1048576.0, p.HandleCount, p.Threads.Count, gdi, usr,
            GC.GetTotalMemory(false) / 1048576.0, gcInfo.TotalCommittedBytes / 1048576.0,
            GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2), GC.GetTotalPauseDuration().TotalMilliseconds, p.TotalProcessorTime.TotalSeconds);
    }
}

/// <summary>
/// Writes one "health:" line to the log every <c>interval</c> (process counters + the streaming engine's own summary), so a multi-hour run can be
/// analysed afterwards: memory/handle/thread trends, GC pressure, send jitter, retransmits, reconnects. Also keeps the last
/// <see cref="History"/> snapshots for the soak assertions and the diagnostics bundle. Holds no handles between ticks.
/// </summary>
public sealed class HealthMonitor : IDisposable
{
    private readonly Action<string> _log;
    private readonly Func<string?>? _engine;
    private readonly Timer _timer;
    private readonly object _gate = new();
    private readonly Queue<ProcessSnapshot> _history = new();
    public const int MaxHistory = 288; // 24 h at 5 min

    public HealthMonitor(Action<string> log, TimeSpan interval, Func<string?>? engineSummary = null, TimeSpan? firstDelay = null)
    {
        _log = log; _engine = engineSummary;
        _timer = new Timer(_ => Tick(), null, firstDelay ?? interval, interval);
    }

    public IReadOnlyList<ProcessSnapshot> History { get { lock (_gate) return _history.ToArray(); } }

    public void Tick()
    {
        try
        {
            var s = ProcessMetrics.Capture();
            lock (_gate) { _history.Enqueue(s); while (_history.Count > MaxHistory) _history.Dequeue(); }
            string? engine = null;
            try { engine = _engine?.Invoke(); } catch (Exception ex) { engine = "engine summary failed: " + ex.Message; }
            _log("health: " + s + (string.IsNullOrEmpty(engine) ? "" : " | " + engine));
        }
        catch { /* diagnostics must never hurt */ }
    }

    public void Dispose() => _timer.Dispose();
}
