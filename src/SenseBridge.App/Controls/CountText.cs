using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using SenseBridge.App.Theme;

namespace SenseBridge.App.Controls;

/// <summary>
/// A number that counts to each new value instead of jumping (SPEC §8.6: battery and percentages change with a smooth
/// counter). <see cref="Format"/> is a format string such as <c>{0:0} %</c>; NaN shows a dash. Live sensor values do
/// not use it: they are shown as they arrive.
/// </summary>
public sealed class CountText : TextBlock
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(nameof(Value), typeof(double),
        typeof(CountText), new FrameworkPropertyMetadata(double.NaN, (d, e) => ((CountText)d).OnValueChanged((double)e.NewValue)));

    public static readonly DependencyProperty FormatProperty = DependencyProperty.Register(nameof(Format), typeof(string),
        typeof(CountText), new FrameworkPropertyMetadata("{0:0}", (d, _) => ((CountText)d).Show()));

    private static readonly DependencyProperty ShownProperty = DependencyProperty.Register("Shown", typeof(double),
        typeof(CountText), new FrameworkPropertyMetadata(0.0, (d, _) => ((CountText)d).Show()));

    public CountText() => Text = "—";

    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public string Format
    {
        get => (string)GetValue(FormatProperty);
        set => SetValue(FormatProperty, value);
    }

    private void OnValueChanged(double value)
    {
        if (double.IsNaN(value))
        {
            BeginAnimation(ShownProperty, null);
            Text = "—";
            return;
        }
        Motion.Ease(this, ShownProperty, value);
        Show();
    }

    private void Show()
    {
        if (double.IsNaN(Value)) return;
        Text = string.Format(CultureInfo.CurrentCulture, Format, Math.Round((double)GetValue(ShownProperty)));
    }
}
