using System.Diagnostics;

namespace SenseBridge.Diagnostics;

/// <summary>A running program that may also drive the controller.</summary>
public sealed record ConflictingProgram(string Name, string Advice);

/// <summary>
/// Read-only scan for other controller programs (SPEC §11, conflict search): they can hold the device, send their
/// own lights and rumble, or show games a second controller. Only process names are read; nothing is changed.
/// </summary>
public static class ConflictCheck
{
    private static readonly (string Process, string Name, string Advice)[] Known =
    [
        ("DS4Windows", "DS4Windows", "Close it, or games may see two controllers and the lights will fight."),
        ("DSX", "DSX", "Close it: both apps would send triggers and lights to the same controller."),
        ("DualSenseX", "DualSenseX", "Close it: both apps would send triggers and lights to the same controller."),
        ("DS4Tool", "DS4Tool", "Close it, or games may see two controllers."),
    ];

    /// <summary>
    /// One look at the running programs: conflicting ones, and whether Steam runs (it may grab the controller when its
    /// PlayStation support is on: worth a hint, not a warning). A single snapshot of the process list, so it is cheap
    /// enough for a background timer; never on the UI thread.
    /// </summary>
    public static (IReadOnlyList<ConflictingProgram> Conflicts, bool SteamRunning) Scan()
    {
        var processes = Process.GetProcesses();
        try
        {
            return Evaluate(processes.Select(p => p.ProcessName));
        }
        finally
        {
            foreach (var p in processes) p.Dispose();
        }
    }

    /// <summary>The verdict for a list of process names (without ".exe").</summary>
    public static (IReadOnlyList<ConflictingProgram> Conflicts, bool SteamRunning) Evaluate(IEnumerable<string> processNames)
    {
        var running = new HashSet<string>(processNames, StringComparer.OrdinalIgnoreCase);
        var found = Known.Where(k => running.Contains(k.Process)).Select(k => new ConflictingProgram(k.Name, k.Advice)).ToList();
        return (found, running.Contains("steam"));
    }
}
