using System.Windows;
using System.Windows.Media;
using SenseBridge.App.Theme;
using SenseBridge.Protocol;

namespace SenseBridge.App.Controls;

/// <summary>Mini touchpad with contact points (SPEC §8.2 item 6). Touch space is 1920 × 1080 (PROTOCOL.md §3.5).</summary>
public sealed class TouchpadView : FrameworkElement
{
    private static readonly Brush Pad = HighContrast.Choose(Color.FromRgb(0x1B, 0x1F, 0x29), SystemColors.WindowColor);
    private static readonly Pen PadRim = Frozen(new Pen(HighContrast.Choose(Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF), SystemColors.WindowTextColor), 1));
    private static readonly Pen Grid = Frozen(new Pen(HighContrast.Choose(Color.FromArgb(0x0D, 0xFF, 0xFF, 0xFF), SystemColors.GrayTextColor), 1));
    private TouchPoint _t0, _t1;
    private bool _pressed;

    public void Update(in ControllerState s)
    {
        if (Same(_t0, s.Touch0) && Same(_t1, s.Touch1) && _pressed == s.IsPressed(Buttons.Touchpad)) return;
        _t0 = s.Touch0;
        _t1 = s.Touch1;
        _pressed = s.IsPressed(Buttons.Touchpad);
        InvalidateVisual();
    }

    private static bool Same(in TouchPoint a, in TouchPoint b) => a.Active == b.Active && a.X == b.X && a.Y == b.Y;

    protected override Size MeasureOverride(Size availableSize)
    {
        var w = double.IsInfinity(availableSize.Width) ? 240 : availableSize.Width;
        return new Size(w, w * 1080 / 1920 * 0.9);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var r = new Rect(0.5, 0.5, Math.Max(0, ActualWidth - 1), Math.Max(0, ActualHeight - 1));
        drawingContext.DrawRoundedRectangle(Pad, PadRim, r, 12, 12);
        for (var i = 1; i < 4; i++)
        {
            var x = r.X + r.Width * i / 4;
            drawingContext.DrawLine(Grid, new Point(x, r.Y + 8), new Point(x, r.Bottom - 8));
        }
        drawingContext.DrawLine(Grid, new Point(r.X + 8, r.Y + r.Height / 2), new Point(r.Right - 8, r.Y + r.Height / 2));

        var accent = TryFindResource("Brush.Accent") as SolidColorBrush ?? new SolidColorBrush(Color.FromRgb(0x5B, 0x8C, 0xFF));
        if (_pressed)
        {
            var tint = new SolidColorBrush(Color.FromArgb(0x26, accent.Color.R, accent.Color.G, accent.Color.B));
            drawingContext.DrawRoundedRectangle(tint, null, r, 12, 12);
        }
        Dot(drawingContext, r, _t0, accent);
        Dot(drawingContext, r, _t1, accent);
    }

    private static void Dot(DrawingContext dc, Rect r, in TouchPoint t, SolidColorBrush accent)
    {
        if (!t.Active) return;
        var p = new Point(r.X + 6 + Math.Clamp(t.X / 1919.0, 0, 1) * (r.Width - 12), r.Y + 6 + Math.Clamp(t.Y / 1079.0, 0, 1) * (r.Height - 12));
        var glow = new RadialGradientBrush(Color.FromArgb(0x80, accent.Color.R, accent.Color.G, accent.Color.B), Color.FromArgb(0, accent.Color.R, accent.Color.G, accent.Color.B));
        dc.DrawEllipse(glow, null, p, 18, 18);
        dc.DrawEllipse(accent, null, p, 7, 7);
    }

    private static T Frozen<T>(T f) where T : Freezable
    {
        f.Freeze();
        return f;
    }
}
