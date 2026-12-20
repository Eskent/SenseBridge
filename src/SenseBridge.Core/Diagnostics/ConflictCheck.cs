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

    public static IReadOnlyList<ConflictingProgram> Run()
    {
        var found = new List<ConflictingProgram>();
        foreach (var (process, name, advice) in Known)
        {
            var running = Process.GetProcessesByName(process);
            if (running.Length > 0) found.Add(new ConflictingProgram(name, advice));
            foreach (var p in running) p.Dispose();
        }
        return found;
    }

    /// <summary>Steam may grab the controller when its PlayStation support is on; worth a hint, not a warning.</summary>
    public static bool SteamRunning()
    {
        var running = Process.GetProcessesByName("steam");
        foreach (var p in running) p.Dispose();
        return running.Length > 0;
    }
}
