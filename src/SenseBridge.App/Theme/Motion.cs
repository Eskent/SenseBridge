using System.Windows;
using System.Windows.Media.Animation;

namespace SenseBridge.App.Theme;

/// <summary>
/// Shared motion rules (SPEC §8.6) for code-driven animation: the slow duration, an interruptible ease, and the
/// Reduce motion switch (the app setting or Windows animations off), which the window keeps up to date.
/// </summary>
public static class Motion
{
    /// <summary><c>Duration.Slow</c> in Tokens.xaml: counters and the accent colour.</summary>
    public static readonly Duration Slow = TimeSpan.FromMilliseconds(400);

    /// <summary>True when changes should be instant.</summary>
    public static bool Reduce { get; set; }

    /// <summary>
    /// Eases <paramref name="property"/> of <paramref name="element"/> to <paramref name="to"/>, starting from wherever a
    /// running animation has got to. Instant before the element is loaded (first value) and under Reduce motion.
    /// </summary>
    public static void Ease(UIElement element, DependencyProperty property, double to)
    {
        ArgumentNullException.ThrowIfNull(element);
        if (Reduce || element is FrameworkElement { IsLoaded: false })
        {
            element.BeginAnimation(property, null);
            element.SetValue(property, to);
            return;
        }
        var animation = new DoubleAnimation(to, Slow) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        element.BeginAnimation(property, animation, HandoffBehavior.SnapshotAndReplace);
    }
}
