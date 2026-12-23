using SenseBridge.Recovery;
using SenseBridge.Settings;

namespace SenseBridge.Tests;

/// <summary>The window always fits on the screen, at any scale; one error box at a time.</summary>
public sealed class WindowFitTests
{
    // A Full HD laptop with a 48 px taskbar at the bottom: the work area in pixels is the same at every scale.
    private static readonly PixelRect FullHd = new(0, 0, 1920, 1032);

    [Theory]
    [InlineData(1.00)]
    [InlineData(1.25)]
    [InlineData(1.50)]
    [InlineData(1.75)]
    [InlineData(2.00)]
    public void TheUsualSizeIsCentredAndNeverSpillsOver(double scale)
    {
        var fit = WindowFit.Fit(FullHd, null, (int)(1360 * scale), (int)(900 * scale));
        Assert.InRange(fit.Left, 0, 1920);
        Assert.InRange(fit.Top, 0, 1032); // the title bar and its buttons are on the screen
        Assert.True(fit.Right <= 1920 && fit.Bottom <= 1032);
        Assert.Equal(Math.Min((int)(1360 * scale), 1920), fit.Width);
        Assert.Equal(Math.Min((int)(900 * scale), 1032), fit.Height);
    }

    [Fact]
    public void ASavedPlaceIsKeptButPulledBackOnScreen()
    {
        Assert.Equal(new PixelRect(100, 80, 1100, 780), WindowFit.Fit(FullHd, new PixelRect(100, 80, 1100, 780), 1360, 900));
        // Half off the right edge and above the top: moved in, size kept.
        Assert.Equal(new PixelRect(920, 0, 1920, 700), WindowFit.Fit(FullHd, new PixelRect(1500, -50, 2500, 650), 1360, 900));
        // Larger than the screen now (a smaller monitor, a higher scale): shrunk to the work area.
        Assert.Equal(FullHd, WindowFit.Fit(FullHd, new PixelRect(-10, -10, 3000, 2000), 1360, 900));
    }

    [Fact]
    public void ASecondMonitorOnTheLeftWorksInItsOwnCoordinates()
    {
        var left = new PixelRect(-2560, 0, 0, 1400);
        var fit = WindowFit.Fit(left, null, 1360, 900);
        Assert.Equal(new PixelRect(-1960, 250, -600, 1150), fit);
    }

    [Fact]
    public void OneErrorBoxAtATimeAndTheSameErrorOnlyNowAndThen()
    {
        long now = 0;
        var throttle = new ErrorThrottle(() => now);
        Assert.True(throttle.ShouldShow("a"));
        Assert.False(throttle.ShouldShow("b")); // a box is open
        throttle.Closed();
        Assert.False(throttle.ShouldShow("a")); // the same one again within 10 s
        Assert.True(throttle.ShouldShow("b"));
        throttle.Closed();
        now = 10_001;
        Assert.True(throttle.ShouldShow("a"));
    }

    [Fact]
    public void OtherProgramsAreFoundInOneLook()
    {
        var (conflicts, steam) = SenseBridge.Diagnostics.ConflictCheck.Evaluate(["explorer", "DS4Windows", "steam", "dsx"]);
        Assert.Equal(["DS4Windows", "DSX"], conflicts.Select(c => c.Name));
        Assert.True(steam);
        Assert.Empty(SenseBridge.Diagnostics.ConflictCheck.Evaluate(["explorer"]).Conflicts);
    }

    [Fact]
    public void NewerControllerProgramsAreKnownOnceEach()
    {
        var (conflicts, _) = SenseBridge.Diagnostics.ConflictCheck.Evaluate(["reWASD", "reWASDEngine", "DualSenseY", "dsz", "FWupdater"]);
        Assert.Equal(["DualSenseY", "DSZ", "reWASD", "PlayStation Accessories"], conflicts.Select(c => c.Name));
        Assert.Equal(SenseBridge.Diagnostics.ConflictKind.Firmware, conflicts[^1].Kind);
    }
}
