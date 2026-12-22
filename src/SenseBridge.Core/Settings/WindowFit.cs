namespace SenseBridge.Settings;

/// <summary>A rectangle in screen pixels (left, top, right, bottom).</summary>
public readonly record struct PixelRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
}

/// <summary>
/// Where the window goes so that all of it, title bar and buttons included, is on the screen: the saved place if that
/// monitor is still there, otherwise the middle of the monitor it opens on, and never larger than that monitor's work
/// area (the screen without the taskbar). A laptop at 150 % has a smaller work area than the window's usual size.
/// </summary>
public static class WindowFit
{
    /// <param name="work">The monitor's work area.</param>
    /// <param name="saved">The saved bounds on that monitor, or null to centre.</param>
    /// <param name="width">The usual width in pixels at that monitor's scale.</param>
    /// <param name="height">The usual height in pixels at that monitor's scale.</param>
    public static PixelRect Fit(PixelRect work, PixelRect? saved, int width, int height)
    {
        var w = Math.Clamp(saved?.Width ?? width, 1, Math.Max(1, work.Width));
        var h = Math.Clamp(saved?.Height ?? height, 1, Math.Max(1, work.Height));
        var x = saved is { } s ? Math.Clamp(s.Left, work.Left, work.Right - w) : work.Left + (work.Width - w) / 2;
        var y = saved is { } t ? Math.Clamp(t.Top, work.Top, work.Bottom - h) : work.Top + (work.Height - h) / 2;
        return new PixelRect(x, y, x + w, y + h);
    }
}
