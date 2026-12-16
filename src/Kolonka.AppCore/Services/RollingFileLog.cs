using System.Collections.Concurrent;
using System.Text;

namespace Kolonka.AppCore.Services;

/// <summary>Limits of <see cref="RollingFileLog"/>. The worst-case disk use is <c>(KeepFiles + 1) * MaxFileBytes</c>, additionally capped by <see cref="MaxTotalBytes"/>.</summary>
public sealed record LogPolicy
{
    public long MaxFileBytes { get; init; } = 1_000_000;
    /// <summary>Rotated files kept next to the live file.</summary>
    public int KeepFiles { get; init; } = 5;
    /// <summary>Rotated files older than this are deleted.</summary>
    public int RetentionDays { get; init; } = 14;
    /// <summary>Hard cap over live + rotated files; oldest rotated files go first.</summary>
    public long MaxTotalBytes { get; init; } = 6_000_000;
    /// <summary>Sustained lines per second written to disk; the excess is dropped and counted.</summary>
    public int MaxLinesPerSecond { get; init; } = 100;
    public int BurstLines { get; init; } = 300;
    /// <summary>Lines waiting for the writer thread; beyond it new lines are dropped (never blocks the caller).</summary>
    public int MaxQueuedLines { get; init; } = 20_000;
    /// <summary>A single line is cut to this many characters.</summary>
    public int MaxLineChars { get; init; } = 4000;
    /// <summary>Collapse consecutive near-identical lines into one "repeated N times" summary.</summary>
    public bool CollapseRepeats { get; init; } = true;
    /// <summary>A line only counts as a repeat when the previous similar one was seen at most this long ago (a storm). Periodic lines (the 5-minute health line) differ only in digits and must never be swallowed.</summary>
    public TimeSpan RepeatWindow { get; init; } = TimeSpan.FromSeconds(5);
}

/// <summary>
/// Append-only log file with rotation, run by its own writer thread: <see cref="Write"/> only enqueues (never touches the disk, never blocks
/// the audio/send threads). Storm protection: consecutive near-identical lines are collapsed into "repeated N times", a token bucket limits the
/// sustained line rate, the queue and every line are bounded, and the files obey <see cref="LogPolicy"/> (size, count, age, total).
/// Never throws: logging must not be able to take the app down.
/// </summary>
public sealed class RollingFileLog : IDisposable
{
    private readonly string _dir, _live;
    private readonly LogPolicy _p;
    private readonly Func<DateTime> _now;
    private readonly ConcurrentQueue<(DateTime At, string Text)> _queue = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly ManualResetEventSlim _idle = new(true);
    private readonly Thread _thread;
    private volatile bool _stop;
    private int _queued;

    // producer-side filter state (guarded by _gate; held only for a few dozen ns)
    private readonly object _gate = new();
    private string _lastKey = "";
    private string _lastLine = "";
    private long _repeats, _lastSeenTick;
    private double _tokens;
    private long _lastTick;
    private long _droppedRate, _droppedQueue;

    // writer-side state
    private StreamWriter? _writer;
    private DateTime _day;
    private long _size;

    public string Directory => _dir;
    public string LiveFile => _live;
    public long LinesWritten { get; private set; }
    public long LinesDropped => Interlocked.Read(ref _droppedRate) + Interlocked.Read(ref _droppedQueue);
    public long LinesSuppressedAsRepeats { get; private set; }

    public RollingFileLog(string directory, LogPolicy? policy = null, Func<DateTime>? now = null)
    {
        _dir = directory; _p = policy ?? new LogPolicy();
        _now = now ?? (() => DateTime.Now);
        _live = Path.Combine(directory, "kolonka.log");
        _tokens = _p.BurstLines; _lastTick = Environment.TickCount64;
        try { System.IO.Directory.CreateDirectory(directory); } catch { }
        try { Enforce(); } catch { }
        _thread = new Thread(Loop) { IsBackground = true, Name = "Kolonka log writer", Priority = ThreadPriority.BelowNormal };
        _thread.Start();
    }

    /// <summary>Legacy shape kept for older callers and tests.</summary>
    public RollingFileLog(string directory, long maxFileBytes, int keepFiles = 5, Func<DateTime>? now = null)
        : this(directory, new LogPolicy { MaxFileBytes = Math.Max(1024, maxFileBytes), KeepFiles = Math.Max(1, keepFiles), MaxTotalBytes = long.MaxValue / 4, CollapseRepeats = false, MaxLinesPerSecond = 0 }, now) { }

    /// <summary>Queues a line. O(1), allocation-light, never blocks on I/O, never throws.</summary>
    public void Write(string line)
    {
        try
        {
            if (_stop) return;
            if (line.Length > _p.MaxLineChars) line = line[.._p.MaxLineChars] + "…";
            string? summary = null, extra = null;
            lock (_gate)
            {
                var key = Key(line);
                long seen = Environment.TickCount64;
                bool storm = seen - _lastSeenTick <= _p.RepeatWindow.TotalMilliseconds;
                _lastSeenTick = seen;
                if (_p.CollapseRepeats && storm && key == _lastKey)
                {
                    _repeats++; LinesSuppressedAsRepeats++;
                    return;
                }
                if (_repeats > 0) summary = $"(previous message repeated {_repeats} more times: {Clip(_lastLine)})";
                _repeats = 0; _lastKey = key; _lastLine = line;

                // token bucket
                long t = Environment.TickCount64;
                _tokens = Math.Min(_p.BurstLines, _tokens + (t - _lastTick) / 1000.0 * _p.MaxLinesPerSecond);
                _lastTick = t;
                if (_p.MaxLinesPerSecond > 0 && _tokens < 1)
                {
                    Interlocked.Increment(ref _droppedRate);
                    return;
                }
                _tokens -= 1;
                long dr = Interlocked.Exchange(ref _droppedRate, 0), dq = Interlocked.Exchange(ref _droppedQueue, 0);
                if (dr + dq > 0) extra = $"(log overload: {dr} line(s) dropped by the rate limit, {dq} by a full queue)";
            }
            if (summary != null) Enqueue(summary);
            if (extra != null) Enqueue(extra);
            Enqueue(line);
        }
        catch { /* never throw into the caller */ }
    }

    /// <summary>Normalised comparison key: digits collapsed so "seq 5"/"seq 6" or changing ports count as the same message.</summary>
    private static string Key(string s)
    {
        var sb = new StringBuilder(Math.Min(s.Length, 200));
        bool d = false;
        for (int i = 0; i < s.Length && sb.Length < 200; i++)
        {
            char c = s[i];
            if (char.IsDigit(c)) { if (!d) sb.Append('#'); d = true; } else { sb.Append(c); d = false; }
        }
        return sb.ToString();
    }

    private static string Clip(string s) => s.Length <= 120 ? s : s[..120] + "…";

    private void Enqueue(string line)
    {
        if (Interlocked.Increment(ref _queued) > _p.MaxQueuedLines)
        {
            Interlocked.Decrement(ref _queued);
            Interlocked.Increment(ref _droppedQueue);
            return;
        }
        _queue.Enqueue((_now(), line));
        _idle.Reset();
        _wake.Set();
    }

    /// <summary>Blocks until everything queued so far is on disk (tests, shutdown).</summary>
    public void Flush(int timeoutMs = 5000) { _idle.Wait(timeoutMs); }

    // ---------------- writer thread ----------------

    private void Loop()
    {
        while (true)
        {
            bool stopping = _stop;
            try
            {
                int n = 0;
                while (_queue.TryDequeue(out var item))
                {
                    Interlocked.Decrement(ref _queued);
                    WriteLine(item.At, item.Text);
                    if (++n >= 512) { _writer?.Flush(); n = 0; }
                }
                _writer?.Flush();
            }
            catch { CloseWriter(); }
            if (_queue.IsEmpty) _idle.Set();
            if (stopping && _queue.IsEmpty) break;
            _wake.WaitOne(500);
        }
        CloseWriter();
    }

    private void WriteLine(DateTime now, string line)
    {
        var text = now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "  " + line;
        if (_writer == null) Open(now);
        else if (now.Date != _day || _size > _p.MaxFileBytes) { CloseWriter(); Rotate(now); Open(now); }
        _writer!.WriteLine(text);
        _size += Encoding.UTF8.GetByteCount(text) + 2;
        LinesWritten++;
    }

    private void Open(DateTime now)
    {
        if (File.Exists(_live) && File.GetLastWriteTime(_live).Date != now.Date) Rotate(now);
        var fs = new FileStream(_live, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        _writer = new StreamWriter(fs, new UTF8Encoding(false), 16 * 1024) { AutoFlush = false };
        _size = fs.Length;
        _day = now.Date;
        if (_size > _p.MaxFileBytes * 2) { CloseWriter(); Rotate(now); Open(now); } // an oversized leftover is archived, not appended to
    }

    private void Rotate(DateTime now)
    {
        try
        {
            if (File.Exists(_live))
            {
                var target = Path.Combine(_dir, $"kolonka-{now:yyyyMMdd-HHmmss-fff}.log");
                File.Move(_live, target, overwrite: true);
            }
        }
        catch { /* if the move fails the live file is truncated below so the cap still holds */
            try { File.WriteAllText(_live, ""); } catch { } }
        try { Enforce(); } catch { }
    }

    /// <summary>Deletes rotated files beyond the count, age and total-size limits (oldest first).</summary>
    private void Enforce()
    {
        var di = new DirectoryInfo(_dir);
        if (!di.Exists) return;
        var rotated = di.GetFiles("kolonka-*.log").OrderByDescending(f => f.Name, StringComparer.Ordinal).ToList();
        var cutoff = _now().AddDays(-_p.RetentionDays);
        long total = File.Exists(_live) ? new FileInfo(_live).Length : 0;
        int kept = 0;
        foreach (var f in rotated)
        {
            bool drop = kept >= _p.KeepFiles || f.LastWriteTime < cutoff || total + f.Length > _p.MaxTotalBytes;
            if (drop) { try { f.Delete(); } catch { } }
            else { kept++; total += f.Length; }
        }
    }

    private void CloseWriter()
    {
        try { _writer?.Dispose(); } catch { }
        _writer = null;
    }

    public void Dispose()
    {
        if (_stop) return;
        try
        {
            string? tail = null;
            lock (_gate) { if (_repeats > 0) tail = $"(previous message repeated {_repeats} more times: {Clip(_lastLine)})"; _repeats = 0; }
            if (tail != null) Enqueue(tail);
        }
        catch { }
        _stop = true;
        _wake.Set();
        try { _thread.Join(3000); } catch { }
    }
}
