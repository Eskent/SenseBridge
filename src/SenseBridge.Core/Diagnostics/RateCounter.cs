using System.Diagnostics;

namespace SenseBridge.Diagnostics;

/// <summary>Snapshot of a report stream: rate and inter-report jitter over the last full second.</summary>
public readonly record struct RateStats(double Hz, double AvgIntervalMs, double MinIntervalMs, double MaxIntervalMs, long Total, long Lost);

/// <summary>Allocation-free report rate / interval counter. One writer thread, any reader thread.</summary>
public sealed class RateCounter
{
    private readonly Lock _lock = new();
    private long _windowStart = Stopwatch.GetTimestamp();
    private long _last;
    private int _count;
    private long _minTicks = long.MaxValue, _maxTicks, _sumTicks;
    private long _total, _lost;
    private RateStats _published;

    public void Tick(int lostSinceLast = 0)
    {
        var now = Stopwatch.GetTimestamp();
        lock (_lock)
        {
            _total++;
            _lost += lostSinceLast;
            if (_last != 0)
            {
                var d = now - _last;
                if (d < _minTicks) _minTicks = d;
                if (d > _maxTicks) _maxTicks = d;
                _sumTicks += d;
            }
            _last = now;
            _count++;
            RollWindow(now);
        }
    }

    public RateStats Snapshot()
    {
        lock (_lock)
        {
            RollWindow(Stopwatch.GetTimestamp());
            return _published;
        }
    }

    private void RollWindow(long now)
    {
        var elapsed = now - _windowStart;
        if (elapsed < Stopwatch.Frequency) return;

        var seconds = (double)elapsed / Stopwatch.Frequency;
        var intervals = Math.Max(_count - 1, 1);
        var msPerTick = 1000.0 / Stopwatch.Frequency;
        _published = new RateStats(
            _count / seconds,
            _count > 1 ? _sumTicks * msPerTick / intervals : 0,
            _count > 1 ? _minTicks * msPerTick : 0,
            _count > 1 ? _maxTicks * msPerTick : 0,
            _total,
            _lost);
        _windowStart = now;
        _count = 0;
        _sumTicks = 0;
        _maxTicks = 0;
        _minTicks = long.MaxValue;
    }
}
