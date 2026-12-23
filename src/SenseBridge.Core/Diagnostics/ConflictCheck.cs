using System.Diagnostics;

namespace SenseBridge.Diagnostics;

/// <summary>How another program gets in the way; the window words the advice in its own language.</summary>
public enum ConflictKind
{
    /// <summary>It sends its own lights and triggers to the same controller.</summary>
    Lights,

    /// <summary>It shows games a controller of its own, so they may see two.</summary>
    SecondController,

    /// <summary>It updates the controller's firmware, which needs the controller to itself.</summary>
    Firmware,
}

/// <summary>A running program that may also drive the controller.</summary>
public sealed record ConflictingProgram(string Name, ConflictKind Kind);

/// <summary>
/// Read-only scan for other controller programs (SPEC §11, conflict search): they can hold the device, send their
/// own lights and rumble, or show games a second controller. Only process names are read; nothing is changed.
/// </summary>
public static class ConflictCheck
{
    // Process names (without ".exe") as the programs ship them; the source of each is noted.
    private static readonly (string Process, string Name, ConflictKind Kind)[] Known =
    [
        ("DS4Windows", "DS4Windows", ConflictKind.SecondController),
        ("DS4Tool", "DS4Tool", ConflictKind.SecondController),
        ("DSX", "DSX", ConflictKind.Lights),
        ("DualSenseX", "DualSenseX", ConflictKind.Lights),
        // DualSenseY-v2 README: "unpack and run DualSenseY.exe".
        ("DualSenseY", "DualSenseY", ConflictKind.Lights),
        // DSZ README and Cargo.toml: dsz.exe, and dsz-arm64.exe on Windows on ARM.
        ("dsz", "DSZ", ConflictKind.Lights),
        ("dsz-arm64", "DSZ", ConflictKind.Lights),
        // reWASD's engine and window, as DSZ lists controller programs (crates/dsz/src/device.rs).
        ("reWASD", "reWASD", ConflictKind.SecondController),
        ("reWASDEngine", "reWASD", ConflictKind.SecondController),
        // Sony's firmware updater, FWupdater.exe (psxhax, "FWupdaterInstaller.exe"); it was renamed PlayStation
        // Accessories, whose own exe name is not confirmed yet.
        ("FWupdater", "PlayStation Accessories", ConflictKind.Firmware),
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
        var found = Known.Where(k => running.Contains(k.Process)).Select(k => new ConflictingProgram(k.Name, k.Kind))
            .DistinctBy(c => c.Name).ToList();
        return (found, running.Contains("steam"));
    }
}
