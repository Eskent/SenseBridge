using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using SenseBridge.Settings;
using SenseBridge.Theming;
using Wpf.Ui.Appearance;

namespace SenseBridge.App.Theme;

/// <summary>
/// Dynamic accent (SPEC §8.4): the UI accent flows into the controller's lightbar colour over 400 ms.
/// <para>
/// Own brushes (<c>Brush.Accent</c>, <c>Brush.Accent.Soft</c>, <c>Brush.Text.OnAccent</c>) animate smoothly; WPF-UI's
/// accent resources are updated once the colour settles, so its controls follow without per-frame resource churn.
/// Too-dark colours are lightened in OKLCH (<see cref="ColorMath.AccentFromLightbar"/>); "Fixed accent" and
/// "Reduce motion" are honoured.
/// </para>
/// </summary>
public sealed class AccentService : IDisposable
{
    private const string AccentKey = "Brush.Accent";
    private const string SoftKey = "Brush.Accent.Soft";
    private const string OnAccentKey = "Brush.Text.OnAccent";
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly Duration Transition = TimeSpan.FromMilliseconds(400);
    private static readonly Rgb TextDark = Rgb.Parse("#0B0D12");
    private static readonly Rgb TextLight = Rgb.Parse("#FFFFFF");

    private readonly SettingsStore _settings;
    private readonly DispatcherTimer _poll;
    private readonly DispatcherTimer _settle;
    private Func<Rgb?>? _lightbar;
    private ResourceDictionary? _scope;
    private Rgb _target;

    public AccentService(SettingsStore settings)
    {
        _settings = settings;
        _target = ColorMath.BrandAccent;
        // Normal priority: the live render loop keeps the dispatcher busy, so Background timers would starve.
        _poll = new DispatcherTimer(DispatcherPriority.Normal) { Interval = PollInterval };
        _poll.Tick += (_, _) => Update();
        _settle = new DispatcherTimer(DispatcherPriority.Normal) { Interval = Transition.TimeSpan + TimeSpan.FromMilliseconds(50) };
        _settle.Tick += (_, _) =>
        {
            _settle.Stop();
            ApplicationAccentColorManager.Apply(ToColor(_target), ApplicationTheme.Dark);
        };
    }

    /// <summary>The colour the accent is moving to (or has reached).</summary>
    public Rgb Current => _target;

    /// <summary>
    /// Publishes the animated brushes into <paramref name="scope"/> (a window's resources) and starts following
    /// <paramref name="lightbar"/>. Not Application.Resources: WPF freezes Freezables there (they are shared across
    /// threads), and a frozen brush cannot animate.
    /// <para>
    /// The brushes always carry an animation (<see cref="Pin"/>). A brush with an animation cannot be frozen, and WPF
    /// otherwise freezes it the first time a Border or Shape draws an outline with it (their cached pens are frozen,
    /// together with the brush).
    /// </para>
    /// </summary>
    public void Start(ResourceDictionary scope, Func<Rgb?> lightbar)
    {
        ArgumentNullException.ThrowIfNull(scope);
        _lightbar = lightbar;
        _scope = scope;
        var resources = scope;
        if (HighContrast.IsOn)
        {
            // High contrast (SPEC §8.9): the accent is the system's Highlight and does not follow the lightbar.
            resources[AccentKey] = Pinned(SystemColors.HighlightColor);
            resources[SoftKey] = Pinned(SystemColors.WindowColor);
            resources[OnAccentKey] = Pinned(SystemColors.HighlightTextColor);
            return;
        }
        resources[AccentKey] = Pinned(ToColor(_target));
        resources[SoftKey] = Pinned(ToColor(_target, 0x33));
        resources[OnAccentKey] = Pinned(ToColor(TextDark));
        ApplicationAccentColorManager.Apply(ToColor(_target), ApplicationTheme.Dark);
        _poll.Start();
    }

    private void Update()
    {
        var appearance = _settings.Current.Appearance;
        var source = appearance.FixedAccent ? null : _lightbar?.Invoke();
        var target = source is { } c ? ColorMath.AccentFromLightbar(c) : ColorMath.BrandAccent;
        if (target == _target) return;
        _target = target;

        var reduceMotion = appearance.ReduceMotion || !SystemParameters.ClientAreaAnimation;
        Animate(_scope!, AccentKey, ToColor(target), reduceMotion);
        Animate(_scope!, SoftKey, ToColor(target, 0x33), reduceMotion);
        Animate(_scope!, OnAccentKey, ToColor(ColorMath.TextOn(target, TextDark, TextLight)), reduceMotion);
        _settle.Stop();
        _settle.Start();
    }

    /// <summary>Animates the brush under <paramref name="key"/>; a frozen brush is replaced by a fresh copy first.</summary>
    private static void Animate(ResourceDictionary resources, string key, Color to, bool instant)
    {
        if (resources[key] is not SolidColorBrush brush || brush.IsFrozen)
        {
            // Should not happen (the brushes are pinned); if it does, carry on with a fresh brush instead of failing.
            Serilog.Log.Warning("Accent brush {Key} was frozen; replacing it", key);
            resources[key] = Pinned(to);
            return;
        }

        if (instant)
        {
            Pin(brush, to);
            return;
        }
        // From the current animated value, so a new target interrupts smoothly (SPEC §8.6).
        var animation = new ColorAnimation(to, Transition)
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        brush.BeginAnimation(SolidColorBrush.ColorProperty, animation, HandoffBehavior.SnapshotAndReplace);
    }

    /// <summary>Holds <paramref name="color"/> through a zero-length animation, so the brush can never be frozen.</summary>
    private static void Pin(SolidColorBrush brush, Color color) =>
        brush.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(color, TimeSpan.Zero), HandoffBehavior.SnapshotAndReplace);

    private static SolidColorBrush Pinned(Color color)
    {
        var brush = new SolidColorBrush(color);
        Pin(brush, color);
        return brush;
    }

    private static Color ToColor(Rgb c, byte alpha = 255) => Color.FromArgb(alpha, c.R, c.G, c.B);

    public void Dispose()
    {
        _poll.Stop();
        _settle.Stop();
    }
}
