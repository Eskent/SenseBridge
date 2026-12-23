using System.Diagnostics;
using SenseBridge.Devices;

namespace SenseBridge.Diagnostics;

/// <summary>
/// Plugs a simulated controller in and out many times, as a loose cable or a dock would, and measures what the
/// process keeps afterwards: threads, handles and managed memory. Each cycle opens a session (its read and write
/// threads, events, buffers) and closes it again, so a leak grows with every cycle (CLI <c>soak</c>, a test).
/// </summary>
public static class HotplugSoak
{
    private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Counts before (after one warm-up cycle, so first-use caches do not count) and after the cycles.</summary>
    public sealed record Result(int Cycles, int ThreadsBefore, int ThreadsAfter, int HandlesBefore, int HandlesAfter,
        long ManagedBefore, long ManagedAfter, TimeSpan Elapsed)
    {
        /// <summary>
        /// Growth with the cycles: one handle every second cycle, or 16 KB a cycle, already counts. A little fixed slack
        /// covers the thread pool and caches.
        /// </summary>
        public bool Leaks => ThreadsAfter - ThreadsBefore > 10 || HandlesAfter - HandlesBefore > Math.Max(20, Cycles / 2) ||
                             ManagedAfter - ManagedBefore > Math.Max(1L << 20, Cycles * 16384L);

        public override string ToString() =>
            $"{Cycles} cycles in {Elapsed.TotalSeconds:0.0} s: threads {ThreadsBefore} → {ThreadsAfter}, " +
            $"handles {HandlesBefore} → {HandlesAfter}, managed {ManagedBefore / 1024} → {ManagedAfter / 1024} KB";
    }

    /// <summary>Runs the cycles; throws <see cref="TimeoutException"/> when a plug or unplug is not noticed in 5 s.</summary>
    public static Result Run(SessionLog log, int cycles)
    {
        ArgumentNullException.ThrowIfNull(log);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(cycles);
        var source = new SimulatedDeviceSource(log, "soak");
        using var manager = new DeviceManager([source]);
        Cycle(source, manager);
        var (threads, handles, managed) = Snapshot();
        var clock = Stopwatch.StartNew();
        for (var i = 0; i < cycles; i++) Cycle(source, manager);
        clock.Stop();
        // The last session closes on a pool thread after its Disconnected event.
        Thread.Sleep(500);
        var (threadsAfter, handlesAfter, managedAfter) = Snapshot();
        return new Result(cycles, threads, threadsAfter, handles, handlesAfter, managed, managedAfter, clock.Elapsed);
    }

    private static void Cycle(SimulatedDeviceSource source, DeviceManager manager)
    {
        source.Plug();
        manager.Scan();
        WaitFor(() => manager.Sessions.Count == 1, "plugged in");
        var device = source.LastOpened!;
        source.Unplug();
        WaitFor(() => manager.Sessions.Count == 0 && device.IsClosed, "unplugged");
    }

    private static void WaitFor(Func<bool> done, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!done())
        {
            if (clock.Elapsed > StepTimeout) throw new TimeoutException($"The simulated controller was not {what} within {StepTimeout.TotalSeconds:0} s.");
            Thread.Sleep(2);
        }
    }

    private static (int Threads, int Handles, long Managed) Snapshot()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        using var process = Process.GetCurrentProcess();
        return (process.Threads.Count, process.HandleCount, GC.GetTotalMemory(forceFullCollection: true));
    }
}
