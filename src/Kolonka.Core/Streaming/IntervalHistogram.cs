using System.Diagnostics;

namespace Kolonka.Core.Streaming;

/// <summary>
/// Allocation-free histogram of durations (100 us buckets up to 100 ms, an overflow bucket above) with exact count, max and mean.
/// <see cref="Record"/> is cheap enough to call per packet; it is meant for one writer thread (readers may see slightly stale numbers).
/// </summary>
public sealed class IntervalHistogram
{
    const double BucketUs = 100;
    const int Buckets = 1000;
    readonly long[] _b = new long[Buckets + 1];
    long _count, _sumTicks, _maxTicks;

    public long Count => Volatile.Read(ref _count);
    public double MaxMs => Volatile.Read(ref _maxTicks) * 1000.0 / Stopwatch.Frequency;
    public double MeanMs => _count == 0 ? 0 : (double)Volatile.Read(ref _sumTicks) / _count * 1000.0 / Stopwatch.Frequency;

    public void Record(long stopwatchTicks)
    {
        if (stopwatchTicks < 0) stopwatchTicks = 0;
        double us = stopwatchTicks * 1_000_000.0 / Stopwatch.Frequency;
        int i = (int)Math.Min(us / BucketUs, Buckets);
        _b[i]++;
        _count++; _sumTicks += stopwatchTicks;
        if (stopwatchTicks > _maxTicks) _maxTicks = stopwatchTicks;
    }

    /// <summary>Upper edge (ms) of the bucket holding the p-th percentile (0..100); 100 us resolution, overflow reported as the max.</summary>
    public double PercentileMs(double p)
    {
        long n = _count;
        if (n == 0) return 0;
        long target = (long)Math.Ceiling(n * Math.Clamp(p, 0, 100) / 100.0), acc = 0;
        for (int i = 0; i <= Buckets; i++)
        {
            acc += _b[i];
            if (acc >= target) return i >= Buckets ? MaxMs : (i + 1) * BucketUs / 1000.0;
        }
        return MaxMs;
    }

    /// <summary>Number of recorded values above <paramref name="ms"/> (bucket resolution 0.1 ms).</summary>
    public long CountAbove(double ms)
    {
        int first = (int)Math.Floor(ms * 1000.0 / BucketUs) + 1; long n = 0;
        for (int i = Math.Clamp(first, 0, Buckets); i <= Buckets; i++) n += _b[i]; // beyond 100 ms only the overflow bucket is known
        return n;
    }

    public void Reset() { Array.Clear(_b); _count = _sumTicks = _maxTicks = 0; }
}
