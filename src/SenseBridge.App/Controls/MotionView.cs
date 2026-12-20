using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using SenseBridge.App.Localization;
using SenseBridge.App.Theme;
using SenseBridge.Protocol;

namespace SenseBridge.App.Controls;

/// <summary>
/// Motion sensors as centred scales with zero in the middle (SPEC §8.2 item 5): "Gyroscope" (pitch, yaw, roll in °/s)
/// and "Accelerometer" (X, Y, Z in g), the value in a plate on the right. Bars follow every update (live sensors are
/// never smoothed); numbers refresh at about 15 Hz so they stay readable. Text is formatted once per DPI where possible.
/// </summary>
public sealed class MotionView : FrameworkElement
{
    private const double GyroRange = 500;  // deg/s at full bar
    private const double AccelRange = 2;   // g at full bar
    private const double RowHeight = 28, HeaderHeight = 26, GroupGap = 10;
    private const double LabelWidth = 56, PlateWidth = 76;
    private static readonly long NumberRefreshTicks = Stopwatch.Frequency / 15;

    // Design colours, or the system's under high contrast (SPEC §8.9).
    private static readonly Brush Track = HighContrast.Choose(Color.FromRgb(0x23, 0x28, 0x36), SystemColors.WindowColor);
    private static readonly Brush Plate = HighContrast.Choose(Color.FromRgb(0x1B, 0x1F, 0x29), SystemColors.WindowColor);
    private static readonly Brush AccelFill = HighContrast.Choose(Color.FromRgb(0xA6, 0x6B, 0xFF), SystemColors.HighlightColor);
    private static readonly Brush Primary = HighContrast.Choose(Color.FromRgb(0xF2, 0xF4, 0xF8), SystemColors.WindowTextColor);
    private static readonly Brush Secondary = HighContrast.Choose(Color.FromRgb(0xA9, 0xB0, 0xC0), SystemColors.WindowTextColor);
    private static readonly Brush Tertiary = HighContrast.Choose(Color.FromRgb(0x8A, 0x92, 0xA4), SystemColors.WindowTextColor);
    private static readonly Pen Zero = Freeze(new Pen(HighContrast.Choose(Color.FromArgb(0x59, 0xFF, 0xFF, 0xFF), SystemColors.WindowTextColor), 1));
    private static readonly Typeface Font = new(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private static readonly Typeface Strong = new(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static readonly string[] Names = ["Motion.Pitch", "Motion.Yaw", "Motion.Roll", "X", "Y", "Z"];
    private static readonly string[] Headers = ["Motion.Gyro", "Motion.Accel"];

    private readonly FormattedText?[] _labels = new FormattedText?[6];
    private readonly FormattedText?[] _headers = new FormattedText?[2];
    private readonly FormattedText?[] _values = new FormattedText?[6];
    private readonly float[] _v = new float[6];
    private double _dpi;
    private long _lastNumbers;

    public MotionView() => Loc.Changed += () =>
    {
        _dpi = 0; // rebuild labels in the new language
        InvalidateVisual();
    };

    public void Update(in ControllerState s)
    {
        _v[0] = s.Gyro.X;
        _v[1] = s.Gyro.Y;
        _v[2] = s.Gyro.Z;
        _v[3] = s.Accel.X;
        _v[4] = s.Accel.Y;
        _v[5] = s.Accel.Z;
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? 320 : availableSize.Width, 2 * HeaderHeight + 6 * RowHeight + GroupGap);

    protected override void OnRender(DrawingContext drawingContext)
    {
        var dc = drawingContext;
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (dpi != _dpi)
        {
            _dpi = dpi;
            for (var i = 0; i < 6; i++)
                _labels[i] = new FormattedText(Names[i].Length == 1 ? Names[i] : Loc.T(Names[i]), CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Font, 13, Secondary, dpi);
            for (var i = 0; i < 2; i++)
                _headers[i] = new FormattedText(Loc.T(Headers[i]), CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Strong, 12, Tertiary, dpi);
            Array.Clear(_values);
        }

        var now = Stopwatch.GetTimestamp();
        var refresh = now - _lastNumbers >= NumberRefreshTicks || _values[0] is null;
        if (refresh) _lastNumbers = now;
        var gyroFill = TryFindResource("Brush.Accent") as Brush ?? AccelFill;

        var y = 0.0;
        for (var i = 0; i < 6; i++)
        {
            if (i % 3 == 0)
            {
                if (i > 0) y += GroupGap;
                dc.DrawText(_headers[i / 3], new Point(0, y + 4));
                y += HeaderHeight;
            }
            var isGyro = i < 3;
            if (refresh)
            {
                var text = _v[i].ToString(isGyro ? "+0.0;−0.0;0.0" : "+0.00;−0.00;0.00", CultureInfo.InvariantCulture);
                _values[i] = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Strong, 13, Primary, dpi);
            }
            Row(dc, i, y, _v[i], isGyro ? GyroRange : AccelRange, isGyro ? gyroFill : AccelFill);
            y += RowHeight;
        }
    }

    private void Row(DrawingContext dc, int i, double y, float value, double range, Brush fill)
    {
        var trackW = Math.Max(10, ActualWidth - LabelWidth - PlateWidth - 12);
        var mid = LabelWidth + trackW / 2;

        dc.DrawText(_labels[i], new Point(0, y + 5));
        dc.DrawRoundedRectangle(Track, null, new Rect(LabelWidth, y + 8, trackW, 12), 6, 6);

        var frac = Math.Clamp(value / range, -1, 1);
        var w = Math.Abs(frac) * trackW / 2;
        if (w > 0.5)
            dc.DrawRoundedRectangle(fill, null, new Rect(frac >= 0 ? mid : mid - w, y + 8, w, 12), 6, 6);
        dc.DrawLine(Zero, new Point(mid, y + 5), new Point(mid, y + 23));

        var plate = new Rect(ActualWidth - PlateWidth, y + 2, PlateWidth, 24);
        dc.DrawRoundedRectangle(Plate, null, plate, 6, 6);
        var text = _values[i]!;
        dc.DrawText(text, new Point(plate.Right - 10 - text.Width, y + 5));
    }

    private static T Freeze<T>(T f) where T : Freezable
    {
        f.Freeze();
        return f;
    }
}
