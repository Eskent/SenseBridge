using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using SenseBridge.Settings;

namespace SenseBridge.App.Services;

/// <summary>
/// Opens the window where it was (on the same monitor, if that is still there) or in the middle of the monitor it opens
/// on, always whole on the screen at any scale, and remembers its bounds and whether it was maximised.
/// </summary>
internal static partial class WindowPlacement
{
    private const int DefaultToNull = 0, DefaultToNearest = 2;
    private const int MaximizedCmd = 3;
    private const uint NoZOrder = 0x0004, NoActivate = 0x0010, NoSize = 0x0001;

    /// <summary>Call from SourceInitialized, before the window shows. <paramref name="usual"/> is the usual size in DIPs.</summary>
    public static void Restore(Window window, AppSettings settings, Size usual)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == 0) return;
        var saved = settings.Window is { } s && s.Right > s.Left && s.Bottom > s.Top ? new Rect32(s.Left, s.Top, s.Right, s.Bottom) : (Rect32?)null;

        // The saved monitor if it is still there; otherwise the one the window is on now.
        var monitor = saved is { } r ? MonitorFromRect(ref r, DefaultToNull) : 0;
        var keepSaved = monitor != 0;
        if (!keepSaved) monitor = MonitorFromWindow(hwnd, DefaultToNearest);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfoW(monitor, ref info)) return;
        var work = info.Work.ToPixels();

        // First onto that monitor, so a different scale there is applied before the size is set.
        SetWindowPos(hwnd, 0, work.Left, work.Top, 0, 0, NoZOrder | NoActivate | NoSize);
        var scale = GetDpiForWindow(hwnd) / 96.0;
        if (scale <= 0) scale = 1;
        window.MinWidth = Math.Min(window.MinWidth, work.Width / scale);
        window.MinHeight = Math.Min(window.MinHeight, work.Height / scale);
        var fit = WindowFit.Fit(work, keepSaved ? saved!.Value.ToPixels() : null, (int)(usual.Width * scale), (int)(usual.Height * scale));
        SetWindowPos(hwnd, 0, fit.Left, fit.Top, fit.Width, fit.Height, NoZOrder | NoActivate);
        if (keepSaved && settings.Window!.Maximized) window.WindowState = WindowState.Maximized;
    }

    /// <summary>The window's normal bounds in screen pixels and whether it is maximised (call while closing).</summary>
    public static WindowSettings? Read(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == 0) return null;
        var placement = new Placement { Length = Marshal.SizeOf<Placement>() };
        if (!GetWindowPlacement(hwnd, ref placement)) return null;
        // The normal bounds come in workspace coordinates: (0, 0) is the corner of the primary monitor's work area.
        var primary = MonitorFromWindow(0, 1);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        var dx = 0;
        var dy = 0;
        if (GetMonitorInfoW(primary, ref info))
        {
            dx = info.Work.Left - info.Monitor.Left;
            dy = info.Work.Top - info.Monitor.Top;
        }
        var n = placement.Normal;
        return new WindowSettings
        {
            Left = n.Left + dx,
            Top = n.Top + dy,
            Right = n.Right + dx,
            Bottom = n.Bottom + dy,
            Maximized = placement.ShowCmd == MaximizedCmd,
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect32(int left, int top, int right, int bottom)
    {
        public int Left = left, Top = top, Right = right, Bottom = bottom;

        public readonly PixelRect ToPixels() => new(Left, Top, Right, Bottom);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public Rect32 Monitor;
        public Rect32 Work;
        public int Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Placement
    {
        public int Length;
        public int Flags;
        public int ShowCmd;
        public int MinX, MinY, MaxX, MaxY;
        public Rect32 Normal;
    }

    [LibraryImport("user32.dll")]
    private static partial nint MonitorFromRect(ref Rect32 rect, int flags);

    [LibraryImport("user32.dll")]
    private static partial nint MonitorFromWindow(nint window, int flags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);

    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(nint window);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPos(nint window, nint after, int x, int y, int cx, int cy, uint flags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetWindowPlacement(nint window, ref Placement placement);
}
