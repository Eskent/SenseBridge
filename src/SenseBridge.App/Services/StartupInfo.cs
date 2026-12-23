namespace SenseBridge.App.Services;

/// <summary>Facts about this run that several parts of the UI need.</summary>
public sealed class StartupInfo
{
    /// <summary>The previous run crashed or was killed; system changes were rolled back at startup.</summary>
    public bool PreviousRunCrashed { get; init; }

    /// <summary>Number of system changes rolled back at startup (crash recovery).</summary>
    public int RolledBack { get; init; }

    /// <summary>Session log replayed instead of real controllers (--demo).</summary>
    public string? DemoFile { get; init; }

    /// <summary>Capture mode (<c>--demo --capture DIR</c>): the window stays off the screen and saves every page as a PNG.</summary>
    public SenseBridge.Diagnostics.CaptureOptions? Capture { get; init; }

    /// <summary>Process start → first rendered frame, filled in by the main window.</summary>
    public double? ColdStartMs { get; set; }
}
