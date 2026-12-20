using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace SenseBridge.Diagnostics;

/// <summary>Process-wide resource usage at one moment (SPEC §7.1 budgets).</summary>
public readonly record struct ProcessSample(
    double CpuPercent,
    double WorkingSetMb,
    double PrivateMb,
    double ManagedHeapMb,
    int Gen0,
    int Gen1,
    int Gen2,
    double TotalGcPauseMs,
    double AllocatedMbPerSecond);

/// <summary>
/// Samples CPU (share of the whole machine, like Task Manager), memory and GC counters.
/// Call <see cref="Sample"/> about once per second from any single thread.
/// </summary>
public sealed class ProcessMetrics
{
    private readonly Process _process = Process.GetCurrentProcess();
    private TimeSpan _lastCpu;
    private long _lastWall;
    private long _lastAllocated;

    public ProcessMetrics()
    {
        _lastCpu = _process.TotalProcessorTime;
        _lastWall = Stopwatch.GetTimestamp();
        _lastAllocated = GC.GetTotalAllocatedBytes();
    }

    public ProcessSample Last { get; private set; }

    public ProcessSample Sample()
    {
        _process.Refresh();
        var cpu = _process.TotalProcessorTime;
        var wall = Stopwatch.GetTimestamp();
        var allocated = GC.GetTotalAllocatedBytes();

        var wallSeconds = (wall - _lastWall) / (double)Stopwatch.Frequency;
        var cpuPercent = wallSeconds > 0
            ? (cpu - _lastCpu).TotalSeconds / wallSeconds / Environment.ProcessorCount * 100
            : 0;
        var allocRate = wallSeconds > 0 ? (allocated - _lastAllocated) / wallSeconds / (1024 * 1024) : 0;

        _lastCpu = cpu;
        _lastWall = wall;
        _lastAllocated = allocated;

        Last = new ProcessSample(
            cpuPercent,
            _process.WorkingSet64 / (1024.0 * 1024),
            _process.PrivateMemorySize64 / (1024.0 * 1024),
            GC.GetTotalMemory(false) / (1024.0 * 1024),
            GC.CollectionCount(0),
            GC.CollectionCount(1),
            GC.CollectionCount(2),
            GC.GetTotalPauseDuration().TotalMilliseconds,
            allocRate);
        return Last;
    }

    public static string Format(in ProcessSample s)
    {
        var sb = new StringBuilder();
        var c = CultureInfo.InvariantCulture;
        sb.Append(c, $"CPU {s.CpuPercent:0.00} %  ·  RAM {s.WorkingSetMb:0} MB (private {s.PrivateMb:0}, managed {s.ManagedHeapMb:0.0})");
        sb.Append(c, $"  ·  GC {s.Gen0}/{s.Gen1}/{s.Gen2}, pause total {s.TotalGcPauseMs:0.0} ms  ·  alloc {s.AllocatedMbPerSecond:0.00} MB/s");
        return sb.ToString();
    }
}
