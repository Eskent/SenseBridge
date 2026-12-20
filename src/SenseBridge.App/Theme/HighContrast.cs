using System.Windows;
using System.Windows.Media;

namespace SenseBridge.App.Theme;

/// <summary>
/// Sits between Tokens.xaml and the styles in App.xaml: empty normally, the system-colour tokens under high contrast.
/// It has to load before Brand.xaml and Controls.xaml, whose StaticResource references are resolved as they load.
/// </summary>
internal sealed class HighContrastTokens : ResourceDictionary
{
    public HighContrastTokens() => HighContrast.Apply(this, Environment.GetCommandLineArgs().Contains("--high-contrast"));
}

/// <summary>
/// Windows high contrast (SPEC §8.9). While it is on, every colour token takes the matching system colour of the
/// user's contrast theme before the window is built: backgrounds become Window, text and outlines WindowText, the
/// accent Highlight. Mica, glows and the lightbar-coloured accent step aside; content colours (the lightbar, the
/// colour picker) stay real. <c>--high-contrast</c> forces it, to check the look without changing Windows.
/// </summary>
public static class HighContrast
{
    private static Color _window, _text, _highlight;

    /// <summary>True when the interface uses the system's high-contrast colours.</summary>
    public static bool IsOn { get; private set; }

    /// <summary>True when <c>--high-contrast</c> forced it; then Windows changes are ignored.</summary>
    public static bool Forced { get; private set; }

    /// <summary>Fills <paramref name="resources"/> with high-contrast tokens when needed (see <see cref="HighContrastTokens"/>).</summary>
    public static void Apply(ResourceDictionary resources, bool force)
    {
        ArgumentNullException.ThrowIfNull(resources);
        Forced = force;
        IsOn = force || SystemParameters.HighContrast;
        if (!IsOn) return;

        _window = SystemColors.WindowColor;
        _text = SystemColors.WindowTextColor;
        _highlight = SystemColors.HighlightColor;
        var onHighlight = SystemColors.HighlightTextColor;

        foreach (var name in (string[])["Bg.Base", "Surface.1", "Surface.2", "Surface.3"]) Token(resources, name, _window);
        foreach (var name in (string[])["Stroke.Subtle", "Stroke.Strong", "Rim", "Text.Primary", "Text.Secondary", "Text.Tertiary",
                                        "Status.Success", "Status.Warning", "Status.Danger"])
            Token(resources, name, _text);
        Token(resources, "Text.OnAccent", onHighlight);
        resources["Color.Accent.Default"] = _highlight;
        resources["Color.Accent.Secondary"] = _highlight;
        resources["Color.Brand.GradientStart"] = _highlight;
        resources["Color.Brand.GradientEnd"] = _highlight;

        foreach (var key in (string[])["Brush.Window", "Brush.Content", "Brush.Scrim", "Brush.Card", "Brush.Card.Hover",
                                       "Brush.Nav.Hover", "Brush.Nav.Selected", "Brush.Accent.Soft"])
            resources[key] = Solid(_window);
        foreach (var key in (string[])["Brush.Card.Stroke", "Brush.Status.Warning.Stroke"]) resources[key] = Solid(_text);
        foreach (var key in (string[])["Brush.Accent", "Brush.Brand.Gradient", "Brush.Hover", "Brush.Led"]) resources[key] = Solid(_highlight);
        resources["Brush.Led.Glow"] = Brushes.Transparent;
        resources["Stroke.Selected"] = new Thickness(2.5);
    }

    /// <summary>
    /// True when the window should be rebuilt: high contrast was switched on or off, or its colours changed.
    /// </summary>
    public static bool Changed() =>
        !Forced && (SystemParameters.HighContrast != IsOn ||
                    (IsOn && (SystemColors.WindowColor != _window || SystemColors.WindowTextColor != _text || SystemColors.HighlightColor != _highlight)));

    /// <summary>A frozen brush for controls that draw themselves: <paramref name="normal"/>, or the high-contrast colour.</summary>
    public static Brush Choose(Color normal, Color highContrast) => Solid(IsOn ? highContrast : normal);

    private static void Token(ResourceDictionary resources, string name, Color color)
    {
        resources[$"Color.{name}"] = color;
        resources[$"Brush.{name}"] = Solid(color);
    }

    private static SolidColorBrush Solid(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
