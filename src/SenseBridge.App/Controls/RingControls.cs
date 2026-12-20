using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using SenseBridge.App.Theme;

namespace SenseBridge.App.Controls;

/// <summary>Battery level as a small ring (header pill, Home). Red at 15 % and below while discharging.</summary>
public sealed class BatteryRing : FrameworkElement
{
    /// <summary>The level drawn: eases to <see cref="Value"/> like the counter beside it (SPEC §8.6).</summary>
    private static readonly DependencyProperty ShownProperty = DependencyProperty.Register("Shown", typeof(double),
        typeof(BatteryRing), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(nameof(Value), typeof(double),
        typeof(BatteryRing), new FrameworkPropertyMetadata(0.0, (d, e) => Motion.Ease((BatteryRing)d, ShownProperty, (double)e.NewValue)));

    public static readonly DependencyProperty IsChargingProperty = DependencyProperty.Register(nameof(IsCharging), typeof(bool),
        typeof(BatteryRing), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ThicknessProperty = DependencyProperty.Register(nameof(Thickness), typeof(double),
        typeof(BatteryRing), new FrameworkPropertyMetadata(2.5, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly Brush TrackBrush = HighContrast.Choose(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF), SystemColors.GrayTextColor);
    private static readonly Brush LowBrush = HighContrast.Choose(Color.FromRgb(0xFF, 0x5C, 0x6C), SystemColors.HighlightColor);
    private static readonly Brush ChargeBrush = HighContrast.Choose(Color.FromRgb(0x3D, 0xD6, 0x8C), SystemColors.HighlightColor);

    /// <summary>Percent, 0-100.</summary>
    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public bool IsCharging
    {
        get => (bool)GetValue(IsChargingProperty);
        set => SetValue(IsChargingProperty, value);
    }

    public double Thickness
    {
        get => (double)GetValue(ThicknessProperty);
        set => SetValue(ThicknessProperty, value);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var size = Math.Min(ActualWidth, ActualHeight);
        if (size <= 0) return;
        var t = Thickness;
        var r = (size - t) / 2;
        var c = new Point(ActualWidth / 2, ActualHeight / 2);
        drawingContext.DrawEllipse(null, new Pen(TrackBrush, t), c, r, r);

        var v = Math.Clamp((double)GetValue(ShownProperty), 0, 100) / 100;
        var brush = IsCharging ? ChargeBrush : v <= 0.15 ? LowBrush : (TryFindResource("Brush.Accent") as Brush ?? ChargeBrush);
        var pen = new Pen(brush, t) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        if (v >= 0.999)
        {
            drawingContext.DrawEllipse(null, pen, c, r, r);
            return;
        }
        if (v <= 0) return;
        var angle = v * 2 * Math.PI;
        var start = new Point(c.X, c.Y - r);
        var end = new Point(c.X + r * Math.Sin(angle), c.Y - r * Math.Cos(angle));
        var figure = new PathFigure { StartPoint = start, IsClosed = false };
        figure.Segments.Add(new ArcSegment(end, new Size(r, r), 0, v > 0.5, SweepDirection.Clockwise, true));
        drawingContext.DrawGeometry(null, pen, new PathGeometry { Figures = { figure } });
    }

    private static T Frozen<T>(T f) where T : Freezable
    {
        f.Freeze();
        return f;
    }
}

/// <summary>
/// Hue ring for the colour editor (SPEC §8.2 item 7): drag around the ring to pick a hue. The ring is drawn once;
/// only the thumb moves. Arrow keys nudge the hue for keyboard users.
/// </summary>
public sealed class HueRing : FrameworkElement
{
    public static readonly DependencyProperty HueProperty = DependencyProperty.Register(nameof(Hue), typeof(double), typeof(HueRing),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public static readonly DependencyProperty SelectedColorProperty = DependencyProperty.Register(nameof(SelectedColor), typeof(Brush),
        typeof(HueRing), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    private const double RingWidth = 18;
    private static readonly Pen ThumbPen = Frozen(new Pen(Brushes.White, 3));
    private static readonly Pen ThumbShadow = Frozen(new Pen(new SolidColorBrush(Color.FromArgb(0x66, 0, 0, 0)), 5));
    private DrawingImage? _ring;
    private double _ringSize;

    public HueRing()
    {
        Focusable = true;
        FocusVisualStyle = null;
        Cursor = Cursors.Hand;
    }

    /// <summary>Hue in degrees, 0-360, 0 = red at the top.</summary>
    public double Hue
    {
        get => (double)GetValue(HueProperty);
        set => SetValue(HueProperty, value);
    }

    /// <summary>Fill of the centre disc: the colour being edited.</summary>
    public Brush? SelectedColor
    {
        get => (Brush?)GetValue(SelectedColorProperty);
        set => SetValue(SelectedColorProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var s = Math.Min(double.IsInfinity(availableSize.Width) ? 180 : availableSize.Width,
            double.IsInfinity(availableSize.Height) ? 180 : availableSize.Height);
        return new Size(s, s);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var size = Math.Min(ActualWidth, ActualHeight);
        if (size <= 0) return;
        if (_ring is null || _ringSize != size) BuildRing(size);
        var origin = new Point((ActualWidth - size) / 2, (ActualHeight - size) / 2);
        drawingContext.DrawImage(_ring, new Rect(origin, new Size(size, size)));

        var c = new Point(ActualWidth / 2, ActualHeight / 2);
        var inner = size / 2 - RingWidth - 10;
        if (SelectedColor is { } fill) drawingContext.DrawEllipse(fill, new Pen(new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF)), 1), c, inner, inner);

        var r = size / 2 - RingWidth / 2;
        var a = Hue * Math.PI / 180;
        var p = new Point(c.X + r * Math.Sin(a), c.Y - r * Math.Cos(a));
        drawingContext.DrawEllipse(null, ThumbShadow, p, RingWidth / 2 + 1, RingWidth / 2 + 1);
        drawingContext.DrawEllipse(null, ThumbPen, p, RingWidth / 2 + 1, RingWidth / 2 + 1);
        if (IsKeyboardFocused)
            drawingContext.DrawEllipse(null, new Pen(TryFindResource("Brush.Accent") as Brush ?? Brushes.White, 2), c, size / 2 + 2, size / 2 + 2);
    }

    private void BuildRing(double size)
    {
        var group = new DrawingGroup();
        var c = new Point(size / 2, size / 2);
        double outer = size / 2, inner = size / 2 - RingWidth;
        const int steps = 180;
        for (var i = 0; i < steps; i++)
        {
            double a0 = i * 2 * Math.PI / steps, a1 = (i + 1.6) * 2 * Math.PI / steps;
            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                ctx.BeginFigure(Polar(c, outer, a0), true, true);
                ctx.LineTo(Polar(c, outer, a1), false, false);
                ctx.LineTo(Polar(c, inner, a1), false, false);
                ctx.LineTo(Polar(c, inner, a0), false, false);
            }
            geo.Freeze();
            var rgb = ViewModels.Hsv.ToRgb(i * 360.0 / steps, 1, 1);
            group.Children.Add(new GeometryDrawing(Frozen(new SolidColorBrush(Color.FromRgb(rgb.R, rgb.G, rgb.B))), null, geo));
        }
        group.Freeze();
        _ring = Frozen(new DrawingImage(group));
        _ringSize = size;
    }

    private static Point Polar(Point c, double r, double a) => new(c.X + r * Math.Sin(a), c.Y - r * Math.Cos(a));

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        CaptureMouse();
        Pick(e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (IsMouseCaptured) Pick(e.GetPosition(this));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (IsMouseCaptured) ReleaseMouseCapture();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        var step = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 15 : 3;
        if (e.Key is Key.Right or Key.Up) Hue = (Hue + step) % 360;
        else if (e.Key is Key.Left or Key.Down) Hue = (Hue - step + 360) % 360;
        else return;
        e.Handled = true;
    }

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e) => InvalidateVisual();

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e) => InvalidateVisual();

    private void Pick(Point p)
    {
        var dx = p.X - ActualWidth / 2;
        var dy = p.Y - ActualHeight / 2;
        var deg = Math.Atan2(dx, -dy) * 180 / Math.PI;
        Hue = Math.Round(deg < 0 ? deg + 360 : deg, 1);
    }

    private static T Frozen<T>(T f) where T : Freezable
    {
        f.Freeze();
        return f;
    }
}

/// <summary>Small line chart of recent input rate (Lab stat tile, SPEC §8.2 item 3).</summary>
public sealed class Sparkline : FrameworkElement
{
    private readonly double[] _data = new double[60];
    private int _count;

    public void SetData(ReadOnlySpan<double> data)
    {
        _count = Math.Min(data.Length, _data.Length);
        data[^_count..].CopyTo(_data);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        if (_count < 2 || ActualWidth <= 0 || ActualHeight <= 0) return;
        double min = double.MaxValue, max = double.MinValue;
        for (var i = 0; i < _count; i++)
        {
            min = Math.Min(min, _data[i]);
            max = Math.Max(max, _data[i]);
        }
        var range = Math.Max(max - min, Math.Max(4, max * 0.04)); // a steady rate draws as a calm line
        var mid = (max + min) / 2;
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            for (var i = 0; i < _count; i++)
            {
                var x = i * ActualWidth / (_data.Length - 1) + (_data.Length - _count) * ActualWidth / (_data.Length - 1);
                var y = ActualHeight / 2 - (_data[i] - mid) / range * (ActualHeight - 2);
                if (i == 0) ctx.BeginFigure(new Point(x, y), false, false);
                else ctx.LineTo(new Point(x, y), true, true);
            }
        }
        geo.Freeze();
        var brush = TryFindResource("Brush.Accent") as Brush ?? Brushes.White;
        drawingContext.DrawGeometry(null, new Pen(brush, 1.5) { LineJoin = PenLineJoin.Round }, geo);
    }
}
