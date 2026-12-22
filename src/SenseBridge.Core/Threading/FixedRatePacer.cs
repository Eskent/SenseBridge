namespace SenseBridge.Threading;

/// <summary>
/// Deadlines of a fixed-rate loop (the 60 Hz sender, the real-time ticker). After a long gap (sleep, a debugger pause,
/// a frozen virtual machine) it carries on from now instead of firing every missed tick at once.
/// </summary>
public sealed class FixedRatePacer(double periodMs, double maxLagMs = 100)
{
    private long _n;
    private double _offsetMs;

    /// <summary>How many times the loop fell behind by more than the allowed lag and started again from now.</summary>
    public long Resyncs { get; private set; }

    /// <summary>The next tick's deadline in milliseconds since the loop started, given the time now.</summary>
    public double Next(double nowMs)
    {
        _n++;
        var deadline = _offsetMs + _n * periodMs;
        if (nowMs - deadline > maxLagMs)
        {
            _offsetMs = nowMs - _n * periodMs;
            deadline = nowMs;
            Resyncs++;
        }
        return deadline;
    }
}
