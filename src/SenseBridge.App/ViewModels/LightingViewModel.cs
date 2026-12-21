using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SenseBridge.App.Localization;
using SenseBridge.App.Services;
using SenseBridge.Lighting;
using SenseBridge.Protocol;
using SenseBridge.Settings;
using SenseBridge.Theming;
using Wpf.Ui.Controls;

namespace SenseBridge.App.ViewModels;

/// <summary>A scene tile. Its preview runs the same <see cref="LightingEngine"/> the host uses.</summary>
public sealed partial class SceneItem : LocalizedObject
{
    private LightingEngine.Channel _channel;

    public SceneItem(LightingScene scene)
    {
        Scene = scene;
        Engine = new LightingEngine(new LightingSettings { Effect = scene.Effect, Colors = [.. scene.Colors], Speed = scene.Speed }.ToParams());
        Preview = new LightbarBrushes();
    }

    public LightingScene Scene { get; }
    public LightingEngine Engine { get; }
    public string Name => Loc.T($"Scene.{Scene.Id}");
    public string Description => Loc.T($"Scene.{Scene.Id}.Tagline");
    public LightbarBrushes Preview { get; }

    [ObservableProperty] private bool _isSelected;

    public void Render(double seconds, in ControllerState input) => Preview.Set(Engine.Lightbar(seconds, input, ref _channel));
}

/// <summary>Mutable brushes for a lightbar preview: updating them repaints without new bindings.</summary>
public sealed class LightbarBrushes
{
    public SolidColorBrush Solid { get; } = new(Colors.Black);
    public RadialGradientBrush Glow { get; } = new() { GradientStops = { new GradientStop(), new GradientStop { Offset = 1 } } };

    public void Set(Rgb c)
    {
        var color = Color.FromRgb(c.R, c.G, c.B);
        if (Solid.Color == color) return;
        Solid.Color = color;
        Glow.GradientStops[0].Color = Color.FromArgb(0xB0, c.R, c.G, c.B);
        Glow.GradientStops[1].Color = Color.FromArgb(0, c.R, c.G, c.B);
    }
}

public sealed class EffectOption(LightEffect effect, SymbolRegular icon, int minColors, int maxColors) : LocalizedObject
{
    public LightEffect Effect { get; } = effect;
    public SymbolRegular Icon { get; } = icon;
    public int MinColors { get; } = minColors;
    public int MaxColors { get; } = maxColors;
    public string Name => LightingViewModel.EffectName(Effect);
    public string Hint => Loc.T($"Effect.{Effect}.Hint");
}

public sealed class LedModeOption(PlayerLedMode mode) : LocalizedObject
{
    public PlayerLedMode Mode { get; } = mode;
    public string Name => Loc.T($"Led.{Mode}");
}

public sealed class MuteOption(MuteLed mode) : LocalizedObject
{
    public MuteLed Mode { get; } = mode;
    public string Name => Loc.T($"Mute.{Mode}");
}

public sealed partial class ColorSlot(Rgb color) : LocalizedObject
{
    public SolidColorBrush Brush { get; } = new(System.Windows.Media.Color.FromRgb(color.R, color.G, color.B));

    [ObservableProperty] private Rgb _color = color;
    [ObservableProperty] private bool _isSelected;

    public string Hex => Color.ToString();

    /// <summary>What screen readers say for the slot: "Colour #FF5E3A".</summary>
    public string Name => Loc.F("Lighting.ColourSlot", Hex);

    partial void OnColorChanged(Rgb value)
    {
        Brush.Color = System.Windows.Media.Color.FromRgb(value.R, value.G, value.B);
        OnPropertyChanged(nameof(Hex));
        OnPropertyChanged(nameof(Name));
    }
}

public sealed partial class LedToggle(int index, Action changed) : LocalizedObject
{
    public int Index { get; } = index;

    /// <summary>"Player LED 3": each of the five toggles has its own name for screen readers.</summary>
    public string Name => Loc.F("Lighting.PlayerLED", Index + 1);

    [ObservableProperty] private bool _isOn;

    partial void OnIsOnChanged(bool value) => changed();
}

/// <summary>
/// Lighting page (SPEC §8.5 item 4, §10.6): scenes, an editor for effect, colours, speed and brightness, player LEDs
/// and the mute LED of the active profile. Every change goes to the host at once (it animates the controller, also with
/// the window closed) and is saved to the profile after a short pause. When another profile becomes active, the page
/// shows its lighting.
/// </summary>
public sealed partial class LightingViewModel : ObservableObject, IDisposable
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly HostClient _host;
    private readonly ProfileLibrary _profiles;
    private string _profileId;
    private readonly DispatcherTimer _save = new() { Interval = TimeSpan.FromMilliseconds(700) };
    private LightingEngine _engine;
    private LightingEngine.Channel _previewChannel;
    private bool _loading;
    private bool _editingColor;
    private double _hue, _sat, _val;

    public LightingViewModel(HostClient host, ProfileLibrary profiles)
    {
        _host = host;
        _profiles = profiles;
        Scenes = [.. LightingScenes.All.Select(s => new SceneItem(s))];
        for (var i = 0; i < 5; i++) PatternLeds.Add(new LedToggle(i, Changed));
        _save.Tick += (_, _) =>
        {
            _save.Stop();
            Save();
        };

        var active = profiles.Active;
        _profileId = active.Id;
        ProfileName = active.Name;
        _engine = new LightingEngine(active.Profile.Lighting.ToParams());
        Load(active.Profile.Lighting);
        profiles.Changed += OnProfilesChanged;
        Loc.Changed += () =>
        {
            MarkScene(_sceneId);
            ProfileName = _profiles.Get(_profileId).Name;
            OnPropertyChanged(nameof(ProfileText));
        };
    }

    /// <summary>The profile whose lighting the page shows and edits.</summary>
    [ObservableProperty] private string _profileName = "";

    public string ProfileText => Loc.F("Lighting.ForProfile", ProfileName);

    partial void OnProfileNameChanged(string value) => OnPropertyChanged(nameof(ProfileText));

    private void OnProfilesChanged()
    {
        var active = _profiles.Active;
        ProfileName = active.Name;
        if (active.Id == _profileId) return;
        // Finish the edit of the profile that was active, then show the new one.
        if (_save.IsEnabled)
        {
            _save.Stop();
            Save();
        }
        _profileId = active.Id;
        var lighting = active.Profile.Lighting;
        _engine = new LightingEngine(lighting.ToParams());
        _previewChannel = default;
        Load(lighting);
        OnPropertyChanged(nameof(KeyColor));
    }

    public IReadOnlyList<SceneItem> Scenes { get; }

    /// <summary>The scenes shown as quick picks on Home.</summary>
    public IReadOnlyList<SceneItem> QuickScenes => [.. Scenes.Where(s => s.Scene.Id is "bridge" or "rainbow" or "neon" or "aurora" or "sunset" or "candle")];

    public IReadOnlyList<EffectOption> Effects { get; } =
    [
        new(LightEffect.Static, SymbolRegular.Circle24, 1, 1),
        new(LightEffect.Breathe, SymbolRegular.WeatherMoon24, 1, 4),
        new(LightEffect.Rainbow, SymbolRegular.Color24, 0, 0),
        new(LightEffect.Flow, SymbolRegular.Drop24, 2, 4),
        new(LightEffect.Heartbeat, SymbolRegular.Heart24, 1, 2),
        new(LightEffect.Aurora, SymbolRegular.Sparkle24, 2, 4),
        new(LightEffect.Candle, SymbolRegular.Fire24, 2, 2),
        new(LightEffect.Battery, SymbolRegular.Battery024, 0, 0),
        new(LightEffect.Reactive, SymbolRegular.Flash24, 2, 2),
        new(LightEffect.Off, SymbolRegular.LightbulbFilament24, 0, 0),
    ];

    public IReadOnlyList<LedModeOption> LedModes { get; } =
        [new(PlayerLedMode.Pattern), new(PlayerLedMode.Battery), new(PlayerLedMode.Scanner), new(PlayerLedMode.Wave), new(PlayerLedMode.Off)];

    public IReadOnlyList<MuteOption> MuteModes { get; } = [new(MuteLed.Off), new(MuteLed.On), new(MuteLed.Pulse)];

    public IReadOnlyList<Swatch> Swatches { get; } =
    [
        new("Blue", "#1F4BFF"), new("Cyan", "#00D4FF"), new("Mint", "#00FFB0"), new("Green", "#2BFF4A"), new("Lime", "#B6FF00"),
        new("Yellow", "#FFD000"), new("Orange", "#FF6A00"), new("Red", "#FF1A2E"), new("Pink", "#FF2BD6"), new("Purple", "#8A2BFF"),
        new("White", "#FFFFFF"),
    ];

    public ObservableCollection<ColorSlot> Colors { get; } = [];
    public ObservableCollection<LedToggle> PatternLeds { get; } = [];
    public LightbarBrushes Preview { get; } = new();
    public ObservableCollection<bool> PreviewLeds { get; } = [false, false, true, false, false];

    [ObservableProperty] private SceneItem? _selectedScene;
    [ObservableProperty] private EffectOption _selectedEffect = null!;
    [ObservableProperty] private ColorSlot? _selectedColor;
    [ObservableProperty] private double _speed = 1;
    [ObservableProperty] private double _brightness = 100;
    [ObservableProperty] private LedModeOption _selectedLedMode = null!;
    [ObservableProperty] private MuteOption _selectedMuteMode = null!;
    [ObservableProperty] private string _sceneTitle = "";
    [ObservableProperty] private bool _usesColors;
    [ObservableProperty] private bool _usesSpeed;
    [ObservableProperty] private bool _canAddColor;
    [ObservableProperty] private bool _canRemoveColor;
    [ObservableProperty] private bool _showPattern;

    // Colour editor (hue ring + brightness + RGB with coloured tracks, SPEC §8.2 item 7)
    [ObservableProperty] private double _editHue;
    [ObservableProperty] private double _editValue;
    [ObservableProperty] private double _editRed;
    [ObservableProperty] private double _editGreen;
    [ObservableProperty] private double _editBlue;
    public LinearGradientBrush RedTrack { get; } = Track();
    public LinearGradientBrush GreenTrack { get; } = Track();
    public LinearGradientBrush BlueTrack { get; } = Track();
    public LinearGradientBrush ValueTrack { get; } = Track();

    /// <summary>Main colour of the current scene for the app accent (null = follow the live lightbar).</summary>
    public Rgb? KeyColor => _engine.KeyColor;

    public static string EffectName(LightEffect e) => Loc.T($"Effect.{e}");

    // ── Per frame (called by the page, about 30 times a second) ───────────

    /// <summary>Animates the scene tiles and the preview strip. <paramref name="input"/> drives battery and reactive scenes.</summary>
    public void Render(double seconds, in ControllerState input, bool tiles)
    {
        if (tiles)
        {
            var demo = DemoInput(seconds, input);
            foreach (var s in Scenes) s.Render(seconds, demo);
        }
        Preview.Set(_engine.Lightbar(seconds, DemoInput(seconds, input), ref _previewChannel));
        var leds = _engine.PlayerLeds(seconds, DemoInput(seconds, input));
        for (var i = 0; i < 5; i++)
        {
            var on = (leds & (1 << i)) != 0;
            if (PreviewLeds[i] != on) PreviewLeds[i] = on;
        }
    }

    /// <summary>Without a controller the previews still need a battery level and the odd press.</summary>
    private static ControllerState DemoInput(double seconds, in ControllerState real)
    {
        if (real.BatteryPercent > 0) return real;
        var phase = seconds % 1.6;
        return new ControllerState
        {
            BatteryPercent = 70,
            Charging = ChargingState.Discharging,
            Buttons = phase < 0.1 ? Buttons.Cross : Buttons.None,
        };
    }

    // ── Selection (lists bind SelectedItem two-way) ────────────────────────

    partial void OnSelectedSceneChanged(SceneItem? value)
    {
        if (_marking || value is null) return;
        _loading = true;
        SelectedEffect = Effects.First(e => e.Effect == value.Scene.Effect);
        SetColors(value.Scene.Colors.Select(Rgb.Parse));
        Speed = value.Scene.Speed;
        _loading = false;
        MarkScene(value.Scene.Id);
        Changed();
    }

    /// <summary>Applies a scene from a quick pick (Home).</summary>
    [RelayCommand]
    private void ApplyScene(SceneItem scene) => SelectedScene = scene;

    partial void OnSelectedEffectChanged(EffectOption value)
    {
        if (_loading || value is null) return;
        _loading = true;
        // Keep the user's colours, but meet the effect's minimum and maximum.
        while (Colors.Count < value.MinColors) Colors.Add(new ColorSlot(Colors.Count == 0 ? Rgb.Parse("#1F4BFF") : Rgb.Parse("#A66BFF")));
        while (value.MaxColors > 0 && Colors.Count > value.MaxColors) Colors.RemoveAt(Colors.Count - 1);
        SelectedColor = Colors.FirstOrDefault();
        _loading = false;
        MarkScene(LightingScenes.Custom);
        Changed();
    }

    partial void OnSelectedColorChanged(ColorSlot? value)
    {
        foreach (var c in Colors) c.IsSelected = c == value;
        if (value is not null) LoadEditor(value.Color);
    }

    [RelayCommand]
    private void AddColor()
    {
        if (!CanAddColor) return;
        var last = Colors.LastOrDefault()?.Color ?? Rgb.Parse("#1F4BFF");
        var o = ColorMath.ToOklch(last);
        var slot = new ColorSlot(ColorMath.FromOklch(o with { H = (o.H + 60) % 360 }));
        Colors.Add(slot);
        SelectedColor = slot;
        MarkScene(LightingScenes.Custom);
        Changed();
    }

    [RelayCommand]
    private void RemoveColor()
    {
        if (!CanRemoveColor || SelectedColor is null) return;
        var i = Colors.IndexOf(SelectedColor);
        Colors.Remove(SelectedColor);
        SelectedColor = Colors[Math.Clamp(i, 0, Colors.Count - 1)];
        MarkScene(LightingScenes.Custom);
        Changed();
    }

    [RelayCommand]
    private void PickSwatch(Swatch swatch)
    {
        if (SelectedColor is null) return;
        SelectedColor.Color = swatch.Rgb;
        LoadEditor(swatch.Rgb);
        MarkScene(LightingScenes.Custom);
        Changed();
    }

    partial void OnSelectedLedModeChanged(LedModeOption value) => Changed();

    partial void OnSelectedMuteModeChanged(MuteOption value) => Changed();

    partial void OnSpeedChanged(double value)
    {
        if (_loading) return;
        MarkScene(LightingScenes.Custom);
        Changed();
    }

    partial void OnBrightnessChanged(double value) => Changed();

    // ── Colour editor ──────────────────────────────────────────────────────

    partial void OnEditHueChanged(double value) => EditorChangedHsv();
    partial void OnEditValueChanged(double value) => EditorChangedHsv();
    partial void OnEditRedChanged(double value) => EditorChangedRgb();
    partial void OnEditGreenChanged(double value) => EditorChangedRgb();
    partial void OnEditBlueChanged(double value) => EditorChangedRgb();

    private void EditorChangedHsv()
    {
        if (_editingColor || SelectedColor is null) return;
        _hue = EditHue;
        _val = EditValue / 100;
        var c = Hsv.ToRgb(_hue, _sat, _val);
        _editingColor = true;
        EditRed = c.R;
        EditGreen = c.G;
        EditBlue = c.B;
        _editingColor = false;
        CommitEditorColor(c);
    }

    private void EditorChangedRgb()
    {
        if (_editingColor || SelectedColor is null) return;
        var c = new Rgb((byte)EditRed, (byte)EditGreen, (byte)EditBlue);
        (_hue, _sat, _val) = Hsv.FromRgb(c, _hue);
        _editingColor = true;
        EditHue = _hue;
        EditValue = _val * 100;
        _editingColor = false;
        CommitEditorColor(c);
    }

    private void CommitEditorColor(Rgb c)
    {
        SelectedColor!.Color = c;
        UpdateTracks(c);
        MarkScene(LightingScenes.Custom);
        Changed();
    }

    private void LoadEditor(Rgb c)
    {
        (_hue, _sat, _val) = Hsv.FromRgb(c, _hue);
        _editingColor = true;
        EditHue = _hue;
        EditValue = _val * 100;
        EditRed = c.R;
        EditGreen = c.G;
        EditBlue = c.B;
        _editingColor = false;
        UpdateTracks(c);
    }

    private void UpdateTracks(Rgb c)
    {
        static void Set(LinearGradientBrush b, Color from, Color to)
        {
            b.GradientStops[0].Color = from;
            b.GradientStops[1].Color = to;
        }
        Set(RedTrack, Color.FromRgb(0, c.G, c.B), Color.FromRgb(255, c.G, c.B));
        Set(GreenTrack, Color.FromRgb(c.R, 0, c.B), Color.FromRgb(c.R, 255, c.B));
        Set(BlueTrack, Color.FromRgb(c.R, c.G, 0), Color.FromRgb(c.R, c.G, 255));
        var bright = Hsv.ToRgb(_hue, _sat, 1);
        Set(ValueTrack, Color.FromRgb(0, 0, 0), Color.FromRgb(bright.R, bright.G, bright.B));
    }

    private static LinearGradientBrush Track() =>
        new() { StartPoint = new System.Windows.Point(0, 0), EndPoint = new System.Windows.Point(1, 0), GradientStops = { new GradientStop(), new GradientStop { Offset = 1 } } };

    // ── State ──────────────────────────────────────────────────────────────

    private void Load(LightingSettings s)
    {
        _loading = true;
        SelectedEffect = Effects.FirstOrDefault(e => e.Effect == s.Effect) ?? Effects[0];
        var p = s.ToParams();
        var colors = new List<Rgb>();
        for (var i = 0; i < p.ColorCount; i++) colors.Add(p.Colors[i]);
        SetColors(colors);
        Speed = Math.Clamp(s.Speed, 0.25, 3);
        Brightness = Math.Clamp(s.Brightness, 5, 100);
        SelectedLedMode = LedModes.FirstOrDefault(m => m.Mode == s.PlayerLeds) ?? LedModes[0];
        SelectedMuteMode = MuteModes.FirstOrDefault(m => m.Mode == s.MuteLed) ?? MuteModes[0];
        for (var i = 0; i < 5; i++) PatternLeds[i].IsOn = (s.PlayerLedPattern & (1 << i)) != 0;
        _loading = false;
        MarkScene(s.Scene);
        RefreshFlags();
    }

    private void SetColors(IEnumerable<Rgb> colors)
    {
        Colors.Clear();
        foreach (var c in colors) Colors.Add(new ColorSlot(c));
        SelectedColor = Colors.FirstOrDefault();
    }

    private string _sceneId = "bridge";
    private bool _marking;

    private void MarkScene(string id)
    {
        _sceneId = id;
        var scene = Scenes.FirstOrDefault(s => s.Scene.Id == id);
        foreach (var s in Scenes) s.IsSelected = s == scene;
        _marking = true;
        SelectedScene = scene;
        _marking = false;
        SceneTitle = scene?.Name ?? Loc.T("Lighting.Custom");
    }

    private void RefreshFlags()
    {
        var e = SelectedEffect;
        UsesColors = e.MaxColors > 0;
        UsesSpeed = e.Effect is not (LightEffect.Static or LightEffect.Off or LightEffect.Battery);
        CanAddColor = e.MaxColors > 0 && Colors.Count < e.MaxColors;
        CanRemoveColor = Colors.Count > Math.Max(1, e.MinColors);
        ShowPattern = SelectedLedMode.Mode == PlayerLedMode.Pattern;
    }

    private LightingSettings Current()
    {
        var pattern = 0;
        for (var i = 0; i < PatternLeds.Count; i++)
            if (PatternLeds[i].IsOn) pattern |= 1 << i;
        return new LightingSettings
        {
            Scene = _sceneId,
            Effect = SelectedEffect.Effect,
            Colors = [.. Colors.Select(c => c.Color.ToString())],
            Speed = Math.Round(Speed, 2),
            Brightness = (int)Math.Round(Brightness),
            PlayerLeds = SelectedLedMode.Mode,
            PlayerLedPattern = pattern,
            MuteLed = SelectedMuteMode.Mode,
        };
    }

    /// <summary>Sends the current state to the host now and schedules a save.</summary>
    private void Changed()
    {
        if (_loading) return;
        RefreshFlags();
        var s = Current();
        var p = s.ToParams();
        _engine = new LightingEngine(p);
        _previewChannel = default;
        _host.SetLighting(p);
        OnPropertyChanged(nameof(KeyColor));
        _save.Stop();
        _save.Start();
    }

    private void Save()
    {
        var s = Current();
        if (_profiles.Exists(_profileId)) _profiles.Edit(_profileId, p => p.Lighting = s);
    }

    public void Dispose()
    {
        if (_save.IsEnabled)
        {
            _save.Stop();
            Save();
        }
    }
}

public sealed class Swatch(string id, string hex) : LocalizedObject
{
    public Rgb Rgb { get; } = Rgb.Parse(hex);
    public SolidColorBrush Brush { get; } = Frozen(new SolidColorBrush(Color.FromRgb(Rgb.Parse(hex).R, Rgb.Parse(hex).G, Rgb.Parse(hex).B)));
    public string Name => Loc.T($"Swatch.{id}");

    private static SolidColorBrush Frozen(SolidColorBrush b)
    {
        b.Freeze();
        return b;
    }
}

/// <summary>HSV helpers for the hue ring (hue 0-360, saturation and value 0-1).</summary>
internal static class Hsv
{
    public static Rgb ToRgb(double h, double s, double v)
    {
        h = ((h % 360) + 360) % 360 / 60;
        var i = (int)Math.Floor(h);
        var f = h - i;
        double p = v * (1 - s), q = v * (1 - s * f), t = v * (1 - s * (1 - f));
        var (r, g, b) = i switch
        {
            0 => (v, t, p),
            1 => (q, v, p),
            2 => (p, v, t),
            3 => (p, q, v),
            4 => (t, p, v),
            _ => (v, p, q),
        };
        return new Rgb((byte)Math.Round(r * 255), (byte)Math.Round(g * 255), (byte)Math.Round(b * 255));
    }

    /// <summary>Hue is kept from <paramref name="previousHue"/> for greys, so dragging to white and back keeps it.</summary>
    public static (double H, double S, double V) FromRgb(Rgb c, double previousHue)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var d = max - min;
        var h = previousHue;
        if (d > 1e-6)
        {
            if (max == r) h = 60 * (((g - b) / d) % 6);
            else if (max == g) h = 60 * ((b - r) / d + 2);
            else h = 60 * ((r - g) / d + 4);
            if (h < 0) h += 360;
        }
        return (h, max <= 0 ? 0 : d / max, max);
    }
}
