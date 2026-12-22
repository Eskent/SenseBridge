using System.Diagnostics;
using System.Runtime.InteropServices;
using SenseBridge.Diagnostics;
using Serilog;

namespace SenseBridge.Threading;

/// <summary>
/// Waitable timer with ~0.5 ms resolution (<c>CREATE_WAITABLE_TIMER_HIGH_RESOLUTION</c>, Windows 10 1803+),
/// falling back to a normal waitable timer. Used instead of <see cref="Thread.Sleep(int)"/> for haptics pacing.
/// </summary>
public sealed partial class HighResolutionTimer : IDisposable
{
    private const uint CreateWaitableTimerHighResolution = 0x00000002;
    private const uint TimerAllAccess = 0x1F0003;
    private const uint Infinite = 0xFFFFFFFF;

    private nint _handle;

    public HighResolutionTimer()
    {
        _handle = CreateWaitableTimerExW(0, null, CreateWaitableTimerHighResolution, TimerAllAccess);
        IsHighResolution = _handle != 0;
        if (_handle == 0)
        {
            _handle = CreateWaitableTimerExW(0, null, 0, TimerAllAccess);
            Log.Warning("High-resolution waitable timer unavailable; using a normal one");
        }
        if (_handle == 0) throw new InvalidOperationException($"CreateWaitableTimerExW failed ({Marshal.GetLastPInvokeError()})");
    }

    public bool IsHighResolution { get; }

    /// <summary>Blocks the calling thread for <paramref name="milliseconds"/> (fractional values are honoured).</summary>
    public void Wait(double milliseconds)
    {
        if (milliseconds <= 0) return;
        var due = -(long)(milliseconds * 10_000); // negative = relative, 100 ns units
        if (!SetWaitableTimer(_handle, ref due, 0, 0, 0, false))
            throw new InvalidOperationException($"SetWaitableTimer failed ({Marshal.GetLastPInvokeError()})");
        _ = WaitForSingleObject(_handle, Infinite);
    }

    public void Dispose()
    {
        if (_handle != 0)
        {
            CloseHandle(_handle);
            _handle = 0;
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateWaitableTimerExW(nint attributes, string? name, uint flags, uint access);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWaitableTimer(nint timer, ref long dueTime, int period, nint completion, nint arg,
        [MarshalAs(UnmanagedType.Bool)] bool resume);

    [LibraryImport("kernel32.dll")]
    private static partial uint WaitForSingleObject(nint handle, uint milliseconds);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);
}

/// <summary>
/// Registers the current thread with the Multimedia Class Scheduler Service ("Pro Audio", "Games", …) for the
/// lifetime of the scope, which gives it a guaranteed CPU share and priority boost. Dispose on the same thread.
/// </summary>
public sealed partial class MmcssScope : IDisposable
{
    private nint _handle;

    public MmcssScope(string task = "Pro Audio")
    {
        uint index = 0;
        _handle = AvSetMmThreadCharacteristicsW(task, ref index);
        if (_handle == 0)
            Log.Warning("MMCSS registration for '{Task}' failed ({Error})", task, Marshal.GetLastPInvokeError());
    }

    public bool IsActive => _handle != 0;

    public void Dispose()
    {
        if (_handle != 0)
        {
            _ = AvRevertMmThreadCharacteristics(_handle);
            _handle = 0;
        }
    }

    [LibraryImport("avrt.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint AvSetMmThreadCharacteristicsW(string taskName, ref uint taskIndex);

    [LibraryImport("avrt.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AvRevertMmThreadCharacteristics(nint handle);
}

/// <summary>
/// Fixed-period ticker on its own MMCSS thread, scheduled against absolute deadlines (no drift).
/// <see cref="Lateness"/> records how late each tick fired — the jitter the haptics engine will see.
/// </summary>
public sealed class RealtimeTicker : IDisposable
{
    private readonly double _periodMs;
    private readonly Action? _onTick;
    private readonly Thread _thread;
    private volatile bool _stop;

    public RealtimeTicker(double periodMs, Action? onTick = null, string mmcssTask = "Pro Audio")
    {
        _periodMs = periodMs;
        _onTick = onTick;
        MmcssTask = mmcssTask;
        _thread = new Thread(Run) { IsBackground = true, Name = $"SB ticker {periodMs:0.##} ms", Priority = ThreadPriority.Highest };
    }

    public string MmcssTask { get; }
    public LatencyHistogram Lateness { get; } = new();
    public bool UsesHighResolutionTimer { get; private set; }
    public bool UsesMmcss { get; private set; }
    public long Ticks => Interlocked.Read(ref _ticks);

    private long _ticks;

    public void Start() => _thread.Start();

    private void Run()
    {
        using var mmcss = new MmcssScope(MmcssTask);
        using var timer = new HighResolutionTimer();
        UsesMmcss = mmcss.IsActive;
        UsesHighResolutionTimer = timer.IsHighResolution;

        var start = Stopwatch.GetTimestamp();
        var tickMs = 1000.0 / Stopwatch.Frequency;
        var pacer = new FixedRatePacer(_periodMs);
        while (!_stop)
        {
            var now = (Stopwatch.GetTimestamp() - start) * tickMs;
            var deadline = pacer.Next(now);
            if (deadline > now) timer.Wait(deadline - now);
            var fired = (Stopwatch.GetTimestamp() - start) * tickMs;
            Lateness.RecordMilliseconds(Math.Max(0, fired - deadline));
            Interlocked.Increment(ref _ticks);
            _onTick?.Invoke();
        }
    }

    public void Dispose()
    {
        _stop = true;
        if (_thread.IsAlive) _thread.Join(500);
    }
}
