using System.Diagnostics;

namespace SenseBridge.Diagnostics;

/// <summary>Percentiles of a latency distribution, in milliseconds.</summary>
public readonly record struct LatencyStats(long Count, double P50Ms, double P99Ms, double MaxMs);

/// <summary>
/// Allocation-free latency histogram with log-spaced buckets from 1 µs to ~1 s. One writer thread, any reader.
/// Resolution is about 6 % per bucket, enough for p50 / p99 budgets (SPEC §7.1).
/// </summary>
public sealed class LatencyHistogram
{
    private const int BucketsPerOctave = 12;
    private const int Octaves = 20; // 1 µs · 2^20 ≈ 1 s
    private const double MinUs = 1.0;

    private readonly long[] _buckets = new long[BucketsPerOctave * Octaves + 1];
    private long _count;
    private long _maxTicks;

    public void RecordTicks(long stopwatchTicks)
    {
        var us = stopwatchTicks * 1_000_000.0 / Stopwatch.Frequency;
        var index = us <= MinUs ? 0 : (int)(Math.Log2(us / MinUs) * BucketsPerOctave);
        if (index >= _buckets.Length) index = _buckets.Length - 1;
        Interlocked.Increment(ref _buckets[index]);
        Interlocked.Increment(ref _count);
        long max;
        while (stopwatchTicks > (max = Interlocked.Read(ref _maxTicks)) &&
               Interlocked.CompareExchange(ref _maxTicks, stopwatchTicks, max) != max)
        {
        }
    }

    public void RecordMilliseconds(double ms) => RecordTicks((long)(ms * Stopwatch.Frequency / 1000.0));

    public void Reset()
    {
        Array.Clear(_buckets);
        Interlocked.Exchange(ref _count, 0);
        Interlocked.Exchange(ref _maxTicks, 0);
    }

    public LatencyStats Snapshot()
    {
        var total = Interlocked.Read(ref _count);
        if (total == 0) return default;
        return new LatencyStats(total, Percentile(0.50, total), Percentile(0.99, total),
            Interlocked.Read(ref _maxTicks) * 1000.0 / Stopwatch.Frequency);
    }

    private double Percentile(double q, long total)
    {
        var target = (long)Math.Ceiling(q * total);
        long seen = 0;
        for (var i = 0; i < _buckets.Length; i++)
        {
            seen += Interlocked.Read(ref _buckets[i]);
            if (seen >= target)
                return MinUs * Math.Pow(2, (i + 1.0) / BucketsPerOctave) / 1000.0; // bucket upper edge, ms
        }
        return Interlocked.Read(ref _maxTicks) * 1000.0 / Stopwatch.Frequency;
    }
}
