using System.Windows;
using System.Windows.Media;
using SenseBridge.App.Theme;
using SenseBridge.Mapping;
using SenseBridge.Profiles;

namespace SenseBridge.App.Controls;

/// <summary>Shared look of the Mapping page's previews: theme brushes picked up once, the accent live.</summary>
public abstract class PreviewBase : FrameworkElement
{
    /// <summary>The window's accent brush (it follows the lightbar), looked up at each render.</summary>
    protected Brush Accent => HighContrast.IsOn ? SystemColors.HighlightBrush : TryFindResource("Brush.Accent") as Brush ?? Brushes.DodgerBlue;
    protected Brush Track => HighContrast.IsOn ? SystemColors.WindowBrush : (Brush)FindResource("Brush.Surface.3");
    protected Brush Faint => HighContrast.IsOn ? SystemColors.GrayTextBrush : (Brush)FindResource("Brush.Stroke.Subtle");
    protected Brush Line => HighContrast.IsOn ? SystemColors.WindowTextBrush : (Brush)FindResource("Brush.Stroke.Strong");
    protected Brush Text => HighContrast.IsOn ? SystemColors.WindowTextBrush : (Brush)FindResource("Brush.Text.Primary");

    protected static Pen P(Brush b, double w) => new(b, w);
}

/// <summary>
/// A stick's field (SPEC §8.5 Mapping: "кривые с живой точкой"): the travel circle, the inner dead zone (a disc, or a
/// cross for axial dead zones), the outer one as a ring, the raw position as a hollow dot and what the game gets as a
/// filled one. Live values are drawn as they are, never smoothed (SPEC §8.6).
/// </summary>
public sealed class StickFieldView : PreviewBase
{
    private StickMapping _mapping = new();
    private byte _x = 128, _y = 128;

    public StickMapping Mapping
    {
        get => _mapping;
        set
        {
            _mapping = value ?? new StickMapping();
            InvalidateVisual();
        }
    }

    public void SetInput(byte x, byte y)
    {
        if (x == _x && y == _y) return;
        (_x, _y) = (x, y);
        InvalidateVisual();
    }

    /// <summary>A square as wide as the column allows, at most <see cref="MaxSide"/>: what it asks for is what it draws in.</summary>
    protected override Size MeasureOverride(Size availableSize)
    {
        var side = Math.Min(MaxSide, Math.Min(availableSize.Width, availableSize.Height));
        return new Size(side, side);
    }

    private const double MaxSide = 200;

    protected override void OnRender(DrawingContext drawingContext)
    {
        var dc = drawingContext;
        var side = Math.Min(ActualWidth, ActualHeight);
        if (side <= 8) return;
        var c = new Point(ActualWidth / 2, ActualHeight / 2);
        var r = side / 2 - 6;
        var m = _mapping;

        dc.DrawEllipse(Track, P(Faint, 1), c, r, r);
        dc.DrawLine(P(Faint, 1), new Point(c.X - r, c.Y), new Point(c.X + r, c.Y));
        dc.DrawLine(P(Faint, 1), new Point(c.X, c.Y - r), new Point(c.X, c.Y + r));

        // Dead zones: what reads as centred, and the edge that already reads as full.
        var inner = Math.Clamp(m.DeadZone, 0, 0.9) * r;
        var zone = Freeze(new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)));
        if (HighContrast.IsOn) zone = SystemColors.GrayTextBrush;
        if (inner > 0)
        {
            if (m.Shape == DeadZoneShape.Axial)
            {
                dc.DrawRectangle(zone, null, new Rect(c.X - inner, c.Y - r, inner * 2, r * 2));
                dc.DrawRectangle(zone, null, new Rect(c.X - r, c.Y - inner, r * 2, inner * 2));
            }
            else dc.DrawEllipse(zone, null, c, inner, inner);
        }
        var outer = (1 - Math.Clamp(m.OuterDeadZone, 0, 0.5)) * r;
        if (outer < r - 0.5) dc.DrawEllipse(null, Dashed(P(Line, 1)), c, outer, outer);

        // Raw position (hollow) and output (filled).
        var rx = StickMath.Normalize(_x);
        var ry = StickMath.Normalize(_y);
        StickMath.Shape(m, _x, _y, out var ox, out var oy);
        var raw = new Point(c.X + rx * r, c.Y + ry * r);
        var output = new Point(c.X + ox * r, c.Y + oy * r);
        dc.DrawLine(P(Faint, 1), raw, output);
        dc.DrawEllipse(null, P(Text, 1.5), raw, 6, 6);
        dc.DrawEllipse(Accent, null, output, 5, 5);
    }

    private static Pen Dashed(Pen p)
    {
        p.DashStyle = new DashStyle([3, 3], 0);
        return p;
    }

    private static T Freeze<T>(T f) where T : Freezable
    {
        f.Freeze();
        return f;
    }
}

/// <summary>The response curve: how far the game's stick moves for each amount of travel, with the live point.</summary>
public sealed class ResponseCurveView : PreviewBase
{
    private StickMapping _mapping = new();
    private float _travel;

    public StickMapping Mapping
    {
        get => _mapping;
        set
        {
            _mapping = value ?? new StickMapping();
            InvalidateVisual();
        }
    }

    /// <summary>Current raw travel from the centre, 0–1.</summary>
    public void SetTravel(float travel)
    {
        travel = Math.Clamp(travel, 0, 1);
        if (Math.Abs(travel - _travel) < 0.002f) return;
        _travel = travel;
        InvalidateVisual();
    }

    /// <summary>A square as wide as the column allows, at most <see cref="MaxSide"/>: what it asks for is what it draws in.</summary>
    protected override Size MeasureOverride(Size availableSize)
    {
        var side = Math.Min(MaxSide, Math.Min(availableSize.Width, availableSize.Height));
        return new Size(side, side);
    }

    private const double MaxSide = 200;

    protected override void OnRender(DrawingContext drawingContext)
    {
        var dc = drawingContext;
        var side = Math.Min(ActualWidth, ActualHeight);
        if (side <= 8) return;
        var box = new Rect((ActualWidth - side) / 2 + 6, (ActualHeight - side) / 2 + 6, side - 12, side - 12);
        dc.DrawRoundedRectangle(Track, P(Faint, 1), box, 8, 8);
        for (var i = 1; i < 4; i++)
        {
            var x = box.X + box.Width * i / 4;
            var y = box.Y + box.Height * i / 4;
            dc.DrawLine(P(Faint, 1), new Point(x, box.Top), new Point(x, box.Bottom));
            dc.DrawLine(P(Faint, 1), new Point(box.Left, y), new Point(box.Right, y));
        }

        var m = _mapping;
        var inner = (float)Math.Clamp(m.DeadZone, 0, 0.9);
        var outer = Math.Max(inner + 0.05f, 1 - (float)Math.Clamp(m.OuterDeadZone, 0, 0.5));
        var curve = double.IsFinite(m.Curve) ? (float)Math.Clamp(m.Curve, 0.3, 3) : 1;
        Point At(float input)
        {
            var o = input <= inner ? 0 : StickMath.Response(Math.Clamp((Math.Min(input, outer) - inner) / (outer - inner), 0, 1), curve);
            return new Point(box.X + input * box.Width, box.Bottom - o * box.Height);
        }

        // The straight line for reference, then the curve.
        dc.DrawLine(P(Faint, 1), new Point(box.Left, box.Bottom), new Point(box.Right, box.Top));
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            g.BeginFigure(At(0), false, false);
            for (var i = 1; i <= 64; i++) g.LineTo(At(i / 64f), true, true);
        }
        geometry.Freeze();
        dc.DrawGeometry(null, P(Accent, 2.5), geometry);
        dc.DrawEllipse(Accent, P(Text, 1.5), At(_travel), 5, 5);
    }
}

/// <summary>A trigger's travel: dead zones shaded at both ends, raw pull as a line, what the game gets as the fill.</summary>
public sealed class TriggerTravelView : PreviewBase
{
    private TriggerMapping _mapping = new();
    private byte _raw;

    public TriggerMapping Mapping
    {
        get => _mapping;
        set
        {
            _mapping = value ?? new TriggerMapping();
            InvalidateVisual();
        }
    }

    public void SetInput(byte raw)
    {
        if (raw == _raw) return;
        _raw = raw;
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize) => new(double.IsInfinity(availableSize.Width) ? 240 : availableSize.Width, 28);

    protected override void OnRender(DrawingContext drawingContext)
    {
        var dc = drawingContext;
        var box = new Rect(0, 4, ActualWidth, 20);
        if (box.Width <= 8) return;
        dc.DrawRoundedRectangle(Track, P(Faint, 1), box, 10, 10);

        var inner = Math.Clamp(_mapping.DeadZone, 0, 0.9);
        var outerEdge = Math.Max(inner + 0.05, 1 - Math.Clamp(_mapping.OuterDeadZone, 0, 0.5));
        var zone = HighContrast.IsOn ? SystemColors.GrayTextBrush : new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF));
        if (inner > 0) dc.DrawRoundedRectangle(zone, null, new Rect(box.X, box.Y, box.Width * inner, box.Height), 10, 10);
        if (outerEdge < 1) dc.DrawRoundedRectangle(zone, null, new Rect(box.X + box.Width * outerEdge, box.Y, box.Width * (1 - outerEdge), box.Height), 10, 10);

        var v = _raw / 255.0;
        var output = v <= inner ? 0 : Math.Clamp((v - inner) / (outerEdge - inner), 0, 1);
        if (output > 0) dc.DrawRoundedRectangle(Accent, null, new Rect(box.X, box.Y + 5, Math.Max(10, box.Width * output), box.Height - 10), 5, 5);
        var x = box.X + box.Width * v;
        dc.DrawLine(P(Text, 2), new Point(x, box.Y - 2), new Point(x, box.Bottom + 2));
    }
}
