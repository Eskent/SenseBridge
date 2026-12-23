using System.ComponentModel;
using System.Windows.Data;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SenseBridge.App.Localization;
using SenseBridge.App.Services;
using SenseBridge.Mapping;
using SenseBridge.Profiles;
using SenseBridge.Protocol;
using SenseBridge.Virtual;

namespace SenseBridge.App.ViewModels;

/// <summary>A chip: a value and its (localized) name.</summary>
public sealed class Choice<T>(T value, Func<string> name) : LocalizedObject
{
    public T Value { get; } = value;
    public string Name => name();
}

/// <summary>A control in the Mapping page's list: a button (by its <see cref="Buttons"/> name) or a stick.</summary>
public sealed partial class ControlItem(string key, string group) : LocalizedObject
{
    public string Key { get; } = key;
    public string GroupKey { get; } = group;
    public string Group => Loc.T($"Mapping.Group.{GroupKey}");
    public string Name => Loc.T($"Control.{Key}");
    public bool IsStick => Key is "LeftStick" or "RightStick";
    public bool IsTrigger => Key is nameof(Buttons.L2) or nameof(Buttons.R2);
    public bool IsGyro => Key == "Gyro";
    public bool IsTouch => Key == "TouchSurface";

    /// <summary>A touchpad zone ("TouchZone.Left"): edited like a button.</summary>
    public bool IsZone => Key.StartsWith("TouchZone.", StringComparison.Ordinal);

    /// <summary>Edited with the button editor: buttons, triggers' presses and touchpad zones.</summary>
    public bool IsButtonLike => !IsStick && !IsGyro && !IsTouch;

    [ObservableProperty] private string _summary = "";
    [ObservableProperty] private bool _isChanged;
}

/// <summary>A step of the macro being edited.</summary>
public sealed partial class MacroStepItem : LocalizedObject
{
    private readonly Action _changed;

    public MacroStepItem(MacroStep step, Action changed)
    {
        Step = step;
        _changed = changed;
        _ms = step.Ms;
    }

    public MacroStep Step { get; }
    public bool IsWait => Step.Kind == MacroStepKind.Wait;

    public string Text => Step.Kind switch
    {
        MacroStepKind.KeyDown => Loc.F("Mapping.Step.KeyDown", KeyCatalog.Caption(Step.Key ?? "")),
        MacroStepKind.KeyUp => Loc.F("Mapping.Step.KeyUp", KeyCatalog.Caption(Step.Key ?? "")),
        MacroStepKind.MouseDown => Loc.F("Mapping.Step.MouseDown", Loc.T($"Mapping.Mouse.{Step.Mouse}")),
        MacroStepKind.MouseUp => Loc.F("Mapping.Step.MouseUp", Loc.T($"Mapping.Mouse.{Step.Mouse}")),
        MacroStepKind.Wheel => Loc.T($"Mapping.Mouse.{Step.Mouse}"),
        MacroStepKind.PadDown => Loc.F("Mapping.Step.PadDown", Loc.T($"Control.{Step.Button}")),
        MacroStepKind.PadUp => Loc.F("Mapping.Step.PadUp", Loc.T($"Control.{Step.Button}")),
        _ => Loc.T("Mapping.Step.Wait"),
    };

    /// <summary>A pause's length in milliseconds, edited in place.</summary>
    [ObservableProperty] private int _ms;

    partial void OnMsChanged(int value)
    {
        Step.Ms = Math.Clamp(value, 1, 10_000);
        _changed();
    }
}

/// <summary>
/// The Mapping page (SPEC §8.5 item 5, §10.7): what each button, stick and trigger of the active profile does. Pick a
/// control on the drawing, in the list or by pressing it; every change is saved to the profile at once and the host
/// applies it. Gamepad targets are named the way games will see them (A/B/X/Y for Xbox 360).
/// </summary>
public sealed partial class MappingViewModel : ObservableObject, IDisposable
{
    private static readonly Buttons[] XboxTargets =
    [
        Buttons.Cross, Buttons.Circle, Buttons.Square, Buttons.Triangle, Buttons.L1, Buttons.R1, Buttons.L2, Buttons.R2,
        Buttons.L3, Buttons.R3, Buttons.Create, Buttons.Options, Buttons.PS,
        Buttons.DpadUp, Buttons.DpadDown, Buttons.DpadLeft, Buttons.DpadRight,
    ];

    private static readonly Buttons[] SonyTargets = [.. XboxTargets, Buttons.Touchpad];

    private readonly ProfileLibrary _profiles;
    private readonly DispatcherTimer _save = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private string _profileId;
    private Profile _working;
    private bool _syncing;

    public MappingViewModel(ShellViewModel shell, ProfileLibrary profiles)
    {
        Shell = shell;
        _profiles = profiles;
        _profileId = profiles.ActiveId;
        _working = profiles.Active.Profile.Copy();

        Controls =
        [
            new("Cross", "Face"), new("Circle", "Face"), new("Square", "Face"), new("Triangle", "Face"),
            new("DpadUp", "Dpad"), new("DpadDown", "Dpad"), new("DpadLeft", "Dpad"), new("DpadRight", "Dpad"),
            new("L1", "Shoulders"), new("R1", "Shoulders"), new("L2", "Shoulders"), new("R2", "Shoulders"),
            new("LeftStick", "Sticks"), new("RightStick", "Sticks"), new("L3", "Sticks"), new("R3", "Sticks"),
            new("Create", "System"), new("Options", "System"), new("PS", "System"), new("Touchpad", "System"), new("Mute", "System"),
            new("Gyro", "Motion"), new("TouchSurface", "Motion"),
            new("TouchZone.Left", "Motion"), new("TouchZone.Right", "Motion"),
            new("TouchZone.TopLeft", "Motion"), new("TouchZone.TopRight", "Motion"), new("TouchZone.BottomLeft", "Motion"), new("TouchZone.BottomRight", "Motion"),
            new("FnLeft", "Edge"), new("FnRight", "Edge"), new("PaddleLeft", "Edge"), new("PaddleRight", "Edge"),
        ];
        var view = CollectionViewSource.GetDefaultView(Controls);
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(ControlItem.GroupKey)));
        // Zones are listed only while the touchpad uses them, in its layout.
        view.Filter = item => item is not ControlItem { IsZone: true } zone ||
                              (_working.Touchpad.Mode == TouchpadMode.Zones && TouchZones.InLayout(zone.Key[10..], _working.Touchpad.Layout));
        ControlsView = view;

        Actions =
        [
            new(MapAction.Default, () => Loc.T("Mapping.Action.Default")),
            new(MapAction.Gamepad, () => Loc.T("Mapping.Action.Gamepad")),
            new(MapAction.Keys, () => Loc.T("Mapping.Action.Keys")),
            new(MapAction.Mouse, () => Loc.T("Mapping.Action.Mouse")),
            new(MapAction.Macro, () => Loc.T("Mapping.Action.Macro")),
            new(MapAction.Profile, () => Loc.T("Mapping.Action.Profile")),
            new(MapAction.Disabled, () => Loc.T("Mapping.Action.Disabled")),
        ];
        MouseActions = [.. Enum.GetValues<MouseAction>().Select(m => new Choice<MouseAction>(m, () => Loc.T($"Mapping.Mouse.{m}")))];
        StickOutputs = [.. Enum.GetValues<StickOutput>().Select(o => new Choice<StickOutput>(o, () => Loc.T($"Mapping.Stick.{o}")))];
        Shapes = [.. Enum.GetValues<DeadZoneShape>().Select(s => new Choice<DeadZoneShape>(s, () => Loc.T($"Mapping.Shape.{s}")))];
        CurvePresets =
        [
            new(1.0, () => Loc.T("Mapping.Curve.Linear")),
            new(1.6, () => Loc.T("Mapping.Curve.Precise")),
            new(2.4, () => Loc.T("Mapping.Curve.VeryPrecise")),
            new(0.6, () => Loc.T("Mapping.Curve.Quick")),
        ];
        AllKeys = [.. KeyCatalog.All.Select(k => new Choice<string>(k.Name, () => KeyCatalog.Caption(k.Name)))];
        GyroOutputs = [.. Enum.GetValues<GyroOutput>().Select(o => new Choice<GyroOutput>(o, () => Loc.T($"Mapping.Gyro.{o}")))];
        GyroActivations = [.. Enum.GetValues<GyroActivation>().Select(a => new Choice<GyroActivation>(a, () => Loc.T($"Mapping.GyroWhen.{a}")))];
        GyroButtons = [.. CompiledProfile.Controls.Select(b => new Choice<string>(b.ToString(), () => Loc.T($"Control.{b}")))];
        TouchModes = [.. Enum.GetValues<TouchpadMode>().Select(m => new Choice<TouchpadMode>(m, () => Loc.T($"Mapping.Touch.{m}")))];
        ZoneLayouts = [.. Enum.GetValues<TouchZoneLayout>().Select(l => new Choice<TouchZoneLayout>(l, () => Loc.T($"Mapping.Zones.{l}")))];
        PadTargets = [.. SonyTargets.Select(b => new Choice<Buttons>(b, () => TargetName(b, _working.Emulation)))];

        _save.Tick += (_, _) => Flush();
        profiles.Changed += OnProfilesChanged;
        shell.EmulationChanged += (_, _) => UpdateEmulationNote();
        Loc.Changed += () =>
        {
            RefreshAll();
            LoadEditor();
        };
        RefreshAll();
        Selected = Controls[0];
    }

    public ShellViewModel Shell { get; }

    public IReadOnlyList<ControlItem> Controls { get; }

    public ICollectionView ControlsView { get; }

    public IReadOnlyList<Choice<MapAction>> Actions { get; }
    public IReadOnlyList<Choice<MouseAction>> MouseActions { get; }
    public IReadOnlyList<Choice<StickOutput>> StickOutputs { get; }
    public IReadOnlyList<Choice<DeadZoneShape>> Shapes { get; }
    public IReadOnlyList<Choice<double>> CurvePresets { get; }
    public IReadOnlyList<Choice<string>> AllKeys { get; }
    public IReadOnlyList<Choice<GyroOutput>> GyroOutputs { get; }
    public IReadOnlyList<Choice<GyroActivation>> GyroActivations { get; }
    public IReadOnlyList<Choice<string>> GyroButtons { get; }
    public IReadOnlyList<Choice<TouchpadMode>> TouchModes { get; }
    public IReadOnlyList<Choice<TouchZoneLayout>> ZoneLayouts { get; }

    /// <summary>Gamepad buttons a macro step can press.</summary>
    public IReadOnlyList<Choice<Buttons>> PadTargets { get; }

    [ObservableProperty] private ControlItem? _selected;
    [ObservableProperty] private string _profileName = "";
    [ObservableProperty] private string _subtitle = "";

    /// <summary>Games see the real controller: gamepad changes wait for emulation.</summary>
    [ObservableProperty] private bool _emulationOff;

    /// <summary>The marked controls on the drawing.</summary>
    [ObservableProperty] private IReadOnlyCollection<string> _changedKeys = [];

    // ── Button editor ──────────────────────────────────────────────────────
    [ObservableProperty] private Choice<MapAction>? _selectedAction;
    [ObservableProperty] private IReadOnlyList<Choice<Buttons>> _targets = [];
    [ObservableProperty] private Choice<Buttons>? _selectedTarget;
    [ObservableProperty] private Choice<MouseAction>? _selectedMouse;
    [ObservableProperty] private IReadOnlyList<string> _keyCaps = [];
    [ObservableProperty] private bool _capturing;
    [ObservableProperty] private IReadOnlyList<Choice<string>> _profileTargets = [];
    [ObservableProperty] private Choice<string>? _selectedProfileTarget;
    [ObservableProperty] private IReadOnlyList<Choice<Activation>> _activations = [];
    [ObservableProperty] private Choice<Activation>? _selectedActivation;

    // ── Stick editor ───────────────────────────────────────────────────────
    [ObservableProperty] private Choice<StickOutput>? _selectedStickOutput;
    [ObservableProperty] private Choice<DeadZoneShape>? _selectedShape;
    [ObservableProperty] private Choice<double>? _selectedCurvePreset;
    [ObservableProperty] private double _deadZone;
    [ObservableProperty] private double _outerDeadZone;
    [ObservableProperty] private double _curve = 1;
    [ObservableProperty] private bool _invertX;
    [ObservableProperty] private bool _invertY;
    [ObservableProperty] private double _mouseSpeed = 1200;

    /// <summary>The selected stick's settings as the previews draw them.</summary>
    [ObservableProperty] private StickMapping _stickPreview = new();

    // ── Trigger editor ─────────────────────────────────────────────────────
    [ObservableProperty] private double _triggerDeadZone;
    [ObservableProperty] private double _triggerOuterDeadZone;
    [ObservableProperty] private TriggerMapping _triggerPreview = new();

    // ── Gyro editor ────────────────────────────────────────────────────────
    [ObservableProperty] private Choice<GyroOutput>? _selectedGyroOutput;
    [ObservableProperty] private Choice<GyroActivation>? _selectedGyroActivation;
    [ObservableProperty] private Choice<string>? _selectedGyroButton;
    [ObservableProperty] private double _gyroSensitivity = 12;
    [ObservableProperty] private double _gyroAcceleration;
    [ObservableProperty] private double _gyroDeadZone = 0.5;
    [ObservableProperty] private bool _gyroInvertX;
    [ObservableProperty] private bool _gyroInvertY;

    /// <summary>How fast the controller turns now, for the gyro editor.</summary>
    [ObservableProperty] private string _gyroNowText = "";

    // ── Touchpad editor ────────────────────────────────────────────────────
    [ObservableProperty] private Choice<TouchpadMode>? _selectedTouchMode;
    [ObservableProperty] private Choice<TouchZoneLayout>? _selectedZoneLayout;
    [ObservableProperty] private double _touchSensitivity = 0.6;

    // ── Macro editor ───────────────────────────────────────────────────────
    [ObservableProperty] private IReadOnlyList<Choice<string>> _macroChoices = [];
    [ObservableProperty] private Choice<string>? _selectedMacro;
    [ObservableProperty] private string _macroName = "";
    [ObservableProperty] private bool _macroRepeat;
    [ObservableProperty] private IReadOnlyList<MacroStepItem> _macroSteps = [];
    [ObservableProperty] private bool _recording;
    private long? _lastRecordMs;

    /// <summary>Keys pressed during this recording: a key let go that is not here was pressed before it began.</summary>
    private readonly HashSet<string> _recordedDown = [];

    public bool IsButton => Selected is { IsButtonLike: true };
    public bool IsGyro => Selected is { IsGyro: true };
    public bool IsTouch => Selected is { IsTouch: true };
    public bool ShowsGyroSettings => IsGyro && SelectedGyroOutput?.Value != GyroOutput.Off;
    public bool ShowsGyroButton => ShowsGyroSettings && SelectedGyroActivation?.Value != GyroActivation.Always;
    public bool ShowsTouchSensitivity => IsTouch && SelectedTouchMode?.Value == TouchpadMode.Mouse;
    public bool ShowsZoneLayout => IsTouch && SelectedTouchMode?.Value == TouchpadMode.Zones;
    public bool ShowsMacro => IsButton && SelectedAction?.Value == MapAction.Macro;
    public bool ShowsMacroEditor => ShowsMacro && SelectedMacro is not null;
    public string GyroSensitivityText => GyroSensitivity.ToString("0", System.Globalization.CultureInfo.CurrentCulture);
    public string GyroAccelerationText => GyroAcceleration.ToString("0.0", System.Globalization.CultureInfo.CurrentCulture);
    public string GyroDeadZoneText => Loc.F("Mapping.DegPerSecond", GyroDeadZone.ToString("0.0", System.Globalization.CultureInfo.CurrentCulture));
    public string TouchSensitivityText => TouchSensitivity.ToString("0.0#", System.Globalization.CultureInfo.CurrentCulture);
    public bool IsStick => Selected is { IsStick: true };
    public bool IsTrigger => Selected is { IsTrigger: true };
    public bool ShowsTargets => IsButton && SelectedAction?.Value == MapAction.Gamepad;
    public bool ShowsKeys => IsButton && SelectedAction?.Value == MapAction.Keys;
    public bool ShowsMouse => IsButton && SelectedAction?.Value == MapAction.Mouse;
    public bool ShowsProfile => IsButton && SelectedAction?.Value == MapAction.Profile;
    public bool ShowsActivation => IsButton && SelectedAction?.Value is MapAction.Gamepad or MapAction.Keys or MapAction.Mouse or MapAction.Profile;
    public bool ShowsMouseSpeed => IsStick && SelectedStickOutput?.Value == StickOutput.Mouse;
    public bool ShowsGamepadNote => EmulationOff && (ShowsTargets ||
                                                     (IsStick && SelectedStickOutput?.Value is StickOutput.LeftStick or StickOutput.RightStick or StickOutput.Dpad) ||
                                                     (IsGyro && SelectedGyroOutput?.Value is GyroOutput.LeftStick or GyroOutput.RightStick));
    public bool ShowsAdminNote => ShowsKeys || ShowsMouse || ShowsMacro || (IsStick && SelectedStickOutput?.Value == StickOutput.Mouse) ||
                                  (IsGyro && SelectedGyroOutput?.Value == GyroOutput.Mouse) || (IsTouch && SelectedTouchMode?.Value == TouchpadMode.Mouse);
    public bool HasNoOtherProfiles => ShowsProfile && ProfileTargets.Count == 0;

    /// <summary>"Press: L3" link under a stick's settings.</summary>
    public string? StickPressKey => Selected?.Key switch { "LeftStick" => "L3", "RightStick" => "R3", _ => null };

    public string PressPointText => Loc.F("Mapping.PressPoint", (int)Math.Round(Math.Max(TriggerDeadZone, 5)));

    public string DeadZoneText => $"{DeadZone:0} %";
    public string OuterDeadZoneText => $"{OuterDeadZone:0} %";
    public string CurveText => Curve.ToString("0.0#", System.Globalization.CultureInfo.CurrentCulture);
    public string TriggerDeadZoneText => $"{TriggerDeadZone:0} %";
    public string TriggerOuterDeadZoneText => $"{TriggerOuterDeadZone:0} %";

    // ── Selection ──────────────────────────────────────────────────────────

    [RelayCommand]
    public void SelectControl(string key)
    {
        if (Controls.FirstOrDefault(c => c.Key == key) is { } item) Selected = item;
    }

    partial void OnSelectedChanged(ControlItem? value)
    {
        Capturing = false;
        Recording = false;
        LoadEditor();
    }

    /// <summary>Fills the editor from the working copy of the profile.</summary>
    private void LoadEditor()
    {
        _syncing = true;
        try
        {
            var mode = _working.Emulation;
            Targets = [.. (mode == EmulationMode.Xbox360 ? XboxTargets : SonyTargets)
                .Select(b => new Choice<Buttons>(b, () => TargetName(b, _working.Emulation)))];
            ProfileTargets = [.. _profiles.All.Where(p => p.Id != _profileId).Select(p => new Choice<string>(p.Id, () => p.Name))];

            MacroChoices = [.. _working.Macros.Select(m => new Choice<string>(m.Id, () => m.Name.Length > 0 ? m.Name : Loc.T("Mapping.UnnamedMacro")))];
            if (Selected is { IsGyro: true })
            {
                var g = _working.Gyro;
                SelectedGyroOutput = GyroOutputs.First(o => o.Value == g.Output);
                SelectedGyroActivation = GyroActivations.First(a => a.Value == g.Activation);
                SelectedGyroButton = GyroButtons.FirstOrDefault(b => b.Value == g.Button) ?? GyroButtons.First(b => b.Value == "L2");
                GyroSensitivity = g.Sensitivity;
                GyroAcceleration = g.Acceleration;
                GyroDeadZone = g.DeadZone;
                GyroInvertX = g.InvertX;
                GyroInvertY = g.InvertY;
            }
            else if (Selected is { IsTouch: true })
            {
                var t = _working.Touchpad;
                SelectedTouchMode = TouchModes.First(m => m.Value == t.Mode);
                SelectedZoneLayout = ZoneLayouts.First(l => l.Value == t.Layout);
                TouchSensitivity = t.Sensitivity;
            }
            else if (Selected is { IsButtonLike: true } button)
            {
                var m = Mapping(button.Key);
                SelectedMacro = MacroChoices.FirstOrDefault(c => c.Value == m.Macro);
                LoadMacro();
                SelectedAction = Actions.First(a => a.Value == m.Action);
                SelectedTarget = Targets.FirstOrDefault(t => t.Value.ToString() == m.Button);
                SelectedMouse = MouseActions.FirstOrDefault(x => x.Value == m.Mouse) ?? MouseActions[0];
                KeyCaps = [.. (m.Keys ?? []).Select(KeyCatalog.Caption)];
                SelectedProfileTarget = ProfileTargets.FirstOrDefault(p => p.Value == m.Profile) ?? (ProfileTargets.Count > 0 ? ProfileTargets[0] : null);
                Activations = ActivationChoices(m.Action);
                SelectedActivation = Activations.FirstOrDefault(a => a.Value == m.Activation) ?? Activations[0];
                if (button.IsTrigger)
                {
                    var t = Trigger(button.Key);
                    TriggerDeadZone = Math.Round(t.DeadZone * 100);
                    TriggerOuterDeadZone = Math.Round(t.OuterDeadZone * 100);
                    TriggerPreview = t with { };
                }
            }
            else if (Selected is { IsStick: true } stick)
            {
                var s = Stick(stick.Key);
                SelectedStickOutput = StickOutputs.First(o => o.Value == s.Output);
                SelectedShape = Shapes.First(x => x.Value == s.Shape);
                DeadZone = Math.Round(s.DeadZone * 100);
                OuterDeadZone = Math.Round(s.OuterDeadZone * 100);
                Curve = Math.Round(s.Curve, 2);
                SelectedCurvePreset = CurvePresets.FirstOrDefault(c => Math.Abs(c.Value - s.Curve) < 0.01);
                InvertX = s.InvertX;
                InvertY = s.InvertY;
                MouseSpeed = s.MouseSpeed;
                StickPreview = s with { };
            }
        }
        finally
        {
            _syncing = false;
        }
        RaiseEditorFlags();
    }

    private void RaiseEditorFlags()
    {
        foreach (var name in (string[])[nameof(IsButton), nameof(IsStick), nameof(IsTrigger), nameof(ShowsTargets), nameof(ShowsKeys),
                     nameof(ShowsMouse), nameof(ShowsProfile), nameof(ShowsActivation), nameof(ShowsMouseSpeed), nameof(ShowsGamepadNote),
                     nameof(ShowsAdminNote), nameof(HasNoOtherProfiles), nameof(StickPressKey), nameof(PressPointText), nameof(IsGyro),
                     nameof(IsTouch), nameof(ShowsGyroSettings), nameof(ShowsGyroButton), nameof(ShowsTouchSensitivity), nameof(ShowsZoneLayout),
                     nameof(ShowsMacro), nameof(ShowsMacroEditor)])
            OnPropertyChanged(name);
    }

    private static IReadOnlyList<Choice<Activation>> ActivationChoices(MapAction action) => action == MapAction.Profile
        ? [new(Activation.Hold, () => Loc.T("Mapping.Activation.WhileHeld")), new(Activation.Toggle, () => Loc.T("Mapping.Activation.Switch"))]
        : [new(Activation.Hold, () => Loc.T("Mapping.Activation.Hold")), new(Activation.Toggle, () => Loc.T("Mapping.Activation.Toggle"))];

    // ── Button edits ───────────────────────────────────────────────────────

    partial void OnSelectedActionChanged(Choice<MapAction>? value)
    {
        if (_syncing || value is null || Selected is not { IsButtonLike: true } button) return;
        var m = Mapping(button.Key);
        m.Action = value.Value;
        // Sensible starting points, so a new action does something at once.
        if (value.Value == MapAction.Gamepad && m.Button is null) m.Button = button.Key == nameof(Buttons.Touchpad) ? nameof(Buttons.Create) : button.Key;
        if (value.Value == MapAction.Mouse) m.Mouse ??= MouseAction.Left;
        if (value.Value == MapAction.Profile && ProfileTargets.Count > 0) m.Profile ??= ProfileTargets[0].Value;
        if (value.Value == MapAction.Macro && (m.Macro is null || _working.Macros.All(x => x.Id != m.Macro)))
        {
            // The profile's first macro, or a new empty one to fill in.
            if (_working.Macros.Count == 0) _working.Macros.Add(new Macro { Id = NewMacroId(), Name = Loc.F("Mapping.MacroName", 1) });
            m.Macro = _working.Macros[0].Id;
        }
        if (value.Value == MapAction.Keys && (m.Keys is null || m.Keys.Count == 0)) Capturing = true;
        if (value.Value is MapAction.Default or MapAction.Disabled) m.Activation = Activation.Hold;
        Store(button.Key, m);
        LoadEditor();
    }

    partial void OnSelectedTargetChanged(Choice<Buttons>? value) => EditButton(m => m.Button = value?.Value.ToString());

    partial void OnSelectedMouseChanged(Choice<MouseAction>? value) => EditButton(m => m.Mouse = value?.Value);

    partial void OnSelectedProfileTargetChanged(Choice<string>? value) => EditButton(m => m.Profile = value?.Value);

    partial void OnSelectedActivationChanged(Choice<Activation>? value) => EditButton(m => m.Activation = value?.Value ?? Activation.Hold);

    /// <summary>A key combination from the capture box or the key list (modifiers first, at most four keys).</summary>
    public void SetKeys(IEnumerable<string> names)
    {
        var keys = names.Distinct().OrderBy(KeyCatalog.ModifierRank).Take(4).ToList();
        EditButton(m => m.Keys = keys);
        KeyCaps = [.. keys.Select(KeyCatalog.Caption)];
        Capturing = false;
    }

    [RelayCommand]
    private void AddKey(Choice<string>? key)
    {
        if (key is null || Selected is not { IsButtonLike: true } button) return;
        var keys = Mapping(button.Key).Keys?.ToList() ?? [];
        if (keys.Count >= 4 || keys.Contains(key.Value)) return;
        keys.Add(key.Value);
        SetKeys(keys);
    }

    [RelayCommand]
    private void ClearKeys()
    {
        EditButton(m => m.Keys = []);
        KeyCaps = [];
        Capturing = true;
    }

    [RelayCommand]
    private void StartCapture() => Capturing = true;

    private void EditButton(Action<ButtonMapping> change)
    {
        if (_syncing || Selected is not { IsButtonLike: true } button) return;
        var m = Mapping(button.Key);
        change(m);
        Store(button.Key, m);
        RaiseEditorFlags();
    }

    private void Store(string key, ButtonMapping m)
    {
        var (table, name) = Table(key);
        if (m.Action == MapAction.Default) table.Remove(name);
        else table[name] = m;
        Changed();
    }

    /// <summary>Buttons live in the profile's button table, touchpad zones in the touchpad's.</summary>
    private (Dictionary<string, ButtonMapping> Table, string Name) Table(string key) =>
        key.StartsWith("TouchZone.", StringComparison.Ordinal) ? (_working.Touchpad.Zones, key[10..]) : (_working.Buttons, key);

    // ── Stick and trigger edits ────────────────────────────────────────────

    partial void OnSelectedStickOutputChanged(Choice<StickOutput>? value) => EditStick(s => s.Output = value?.Value ?? StickOutput.Default);

    partial void OnSelectedShapeChanged(Choice<DeadZoneShape>? value) => EditStick(s => s.Shape = value?.Value ?? DeadZoneShape.Radial);

    partial void OnSelectedCurvePresetChanged(Choice<double>? value)
    {
        if (value is not null && !_syncing) Curve = value.Value;
    }

    partial void OnDeadZoneChanged(double value)
    {
        OnPropertyChanged(nameof(DeadZoneText));
        EditStick(s => s.DeadZone = Math.Round(value) / 100);
    }

    partial void OnOuterDeadZoneChanged(double value)
    {
        OnPropertyChanged(nameof(OuterDeadZoneText));
        EditStick(s => s.OuterDeadZone = Math.Round(value) / 100);
    }

    partial void OnCurveChanged(double value)
    {
        OnPropertyChanged(nameof(CurveText));
        if (!_syncing)
        {
            _syncing = true;
            SelectedCurvePreset = CurvePresets.FirstOrDefault(c => Math.Abs(c.Value - value) < 0.01);
            _syncing = false;
        }
        EditStick(s => s.Curve = Math.Round(value, 2));
    }

    partial void OnInvertXChanged(bool value) => EditStick(s => s.InvertX = value);

    partial void OnInvertYChanged(bool value) => EditStick(s => s.InvertY = value);

    partial void OnMouseSpeedChanged(double value) => EditStick(s => s.MouseSpeed = Math.Round(value / 50) * 50);

    partial void OnTriggerDeadZoneChanged(double value)
    {
        OnPropertyChanged(nameof(TriggerDeadZoneText));
        OnPropertyChanged(nameof(PressPointText));
        EditTrigger(t => t.DeadZone = Math.Round(value) / 100);
    }

    partial void OnTriggerOuterDeadZoneChanged(double value)
    {
        OnPropertyChanged(nameof(TriggerOuterDeadZoneText));
        EditTrigger(t => t.OuterDeadZone = Math.Round(value) / 100);
    }

    private void EditStick(Action<StickMapping> change)
    {
        if (_syncing || Selected is not { IsStick: true } stick) return;
        var s = Stick(stick.Key);
        change(s);
        StickPreview = s with { };
        Changed();
        RaiseEditorFlags();
    }

    private void EditTrigger(Action<TriggerMapping> change)
    {
        if (_syncing || Selected is not { IsTrigger: true } trigger) return;
        var t = Trigger(trigger.Key);
        change(t);
        TriggerPreview = t with { };
        Changed();
    }

    [RelayCommand]
    private void ResetControl()
    {
        if (Selected is not { } item) return;
        switch (item.Key)
        {
            case "LeftStick":
                _working.LeftStick = new StickMapping();
                break;
            case "RightStick":
                _working.RightStick = new StickMapping();
                break;
            case "Gyro":
                _working.Gyro = new GyroMapping();
                break;
            case "TouchSurface":
                _working.Touchpad = new TouchpadMapping { Zones = _working.Touchpad.Zones };
                ControlsView.Refresh();
                break;
            default:
                Table(item.Key).Table.Remove(Table(item.Key).Name);
                if (item.Key == nameof(Buttons.L2)) _working.LeftTrigger = new TriggerMapping();
                if (item.Key == nameof(Buttons.R2)) _working.RightTrigger = new TriggerMapping();
                break;
        }
        Changed();
        LoadEditor();
    }

    [RelayCommand]
    private void ResetAll()
    {
        _working.Buttons.Clear();
        _working.LeftStick = new StickMapping();
        _working.RightStick = new StickMapping();
        _working.LeftTrigger = new TriggerMapping();
        _working.RightTrigger = new TriggerMapping();
        _working.Gyro = new GyroMapping();
        _working.Touchpad = new TouchpadMapping();
        ControlsView.Refresh();
        Changed();
        LoadEditor();
    }

    [RelayCommand]
    private void OpenEmulation() => Shell.Navigate("virtual");

    /// <summary>The profile was imported and not confirmed: keys, mouse and macros set here stay off in the host.</summary>
    [ObservableProperty] private bool _unconfirmed;

    [RelayCommand]
    private void OpenProfiles() => Shell.Navigate("profiles");

    // ── Profile data ───────────────────────────────────────────────────────

    private ButtonMapping Mapping(string key)
    {
        var (table, name) = Table(key);
        return table.TryGetValue(name, out var m) && m is not null ? m with { Keys = m.Keys?.ToList() } : new ButtonMapping();
    }

    private StickMapping Stick(string key) => key == "LeftStick" ? _working.LeftStick : _working.RightStick;

    private TriggerMapping Trigger(string key) => key == nameof(Buttons.L2) ? _working.LeftTrigger : _working.RightTrigger;

    /// <summary>The working copy changed: refresh the list and save soon (sliders send many changes).</summary>
    private void Changed()
    {
        RefreshAll();
        _save.Stop();
        _save.Start();
    }

    private void Flush()
    {
        _save.Stop();
        if (_profiles.Exists(_profileId)) _profiles.Save(_profileId, _working.Copy());
    }

    private void OnProfilesChanged()
    {
        var active = _profiles.Active;
        if (active.Id == _profileId)
        {
            // Our own save comes back here; another page (reset, import) can change the file too.
            if (!_save.IsEnabled && ProfileJson.Write(active.Profile) != ProfileJson.Write(_working))
            {
                _working = active.Profile.Copy();
                RefreshAll();
                LoadEditor();
            }
            else RefreshHeader();
            return;
        }
        if (_save.IsEnabled) Flush();
        _profileId = active.Id;
        _working = active.Profile.Copy();
        RefreshAll();
        LoadEditor();
    }

    private void RefreshAll()
    {
        RefreshHeader();
        var changed = new List<string>();
        foreach (var c in Controls)
        {
            c.Summary = Summary(c);
            c.IsChanged = c.Key switch
            {
                "LeftStick" or "RightStick" => !IsDefault(Stick(c.Key)),
                "Gyro" => _working.Gyro != new GyroMapping(),
                "TouchSurface" => _working.Touchpad.Mode != TouchpadMode.Default || _working.Touchpad.Sensitivity != new TouchpadMapping().Sensitivity,
                _ => Table(c.Key).Table.ContainsKey(Table(c.Key).Name) || (c.IsTrigger && !IsDefault(Trigger(c.Key))),
            };
            if (c.IsChanged && !c.IsZone && !c.IsGyro && !c.IsTouch) changed.Add(c.Key);
        }
        ChangedKeys = changed;
    }

    private void RefreshHeader()
    {
        ProfileName = ProfileLibrary.NameOf(_profileId, _working);
        Subtitle = Loc.F("Mapping.Subtitle", ProfileName);
        Unconfirmed = _working.Unconfirmed;
        UpdateEmulationNote();
    }

    private void UpdateEmulationNote()
    {
        EmulationOff = _working.Emulation == EmulationMode.Off;
        OnPropertyChanged(nameof(ShowsGamepadNote));
    }

    private string Summary(ControlItem c)
    {
        if (c.IsGyro)
        {
            var g = _working.Gyro;
            return g.Output == GyroOutput.Off ? Loc.T("Mapping.Gyro.Off")
                : g.Activation == GyroActivation.Always ? Loc.T($"Mapping.Gyro.{g.Output}")
                : Loc.F("Mapping.GyroWith", Loc.T($"Mapping.Gyro.{g.Output}"), Loc.T($"Control.{g.Button}"));
        }
        if (c.IsTouch) return Loc.T($"Mapping.Touch.{_working.Touchpad.Mode}");
        if (c.IsStick)
        {
            var s = Stick(c.Key);
            var text = Loc.T($"Mapping.Stick.{s.Output}");
            return s.DeadZone > 0 || s.OuterDeadZone > 0 || s.Curve != 1 || s.InvertX || s.InvertY ? Loc.F("Mapping.Tuned", text) : text;
        }
        var m = Mapping(c.Key);
        var summary = m.Action switch
        {
            MapAction.Gamepad when Enum.TryParse<Buttons>(m.Button, out var t) => "→ " + TargetName(t, _working.Emulation),
            MapAction.Keys => string.Join(" + ", (m.Keys ?? []).Select(KeyCatalog.Caption)),
            MapAction.Mouse when m.Mouse is { } mouse => Loc.T($"Mapping.Mouse.{mouse}"),
            MapAction.Profile => Loc.F("Mapping.ToProfile", _profiles.Exists(m.Profile ?? "") ? _profiles.Get(m.Profile!).Name : "?"),
            MapAction.Macro => Loc.F("Mapping.ToMacro", _working.Macros.FirstOrDefault(x => x.Id == m.Macro)?.Name ?? "?"),
            MapAction.Disabled => Loc.T("Mapping.Action.Disabled"),
            _ => _working.Emulation == EmulationMode.Off || c.IsZone || c.Key is "Touchpad" or "Mute" || c.Key.StartsWith("Fn", StringComparison.Ordinal) ||
                 c.Key.StartsWith("Paddle", StringComparison.Ordinal)
                ? Loc.T("Mapping.Unchanged")
                : TargetName(Enum.Parse<Buttons>(c.Key), _working.Emulation),
        };
        if (m.Action is MapAction.Gamepad or MapAction.Keys or MapAction.Mouse && m.Activation == Activation.Toggle)
            summary = Loc.F("Mapping.AsToggle", summary);
        if (c.IsTrigger && !IsDefault(Trigger(c.Key))) summary = Loc.F("Mapping.Tuned", summary);
        return summary;
    }

    // ── Gyro edits ─────────────────────────────────────────────────────────

    partial void OnSelectedGyroOutputChanged(Choice<GyroOutput>? value) => EditGyro(g => g.Output = value?.Value ?? GyroOutput.Off);

    partial void OnSelectedGyroActivationChanged(Choice<GyroActivation>? value) => EditGyro(g => g.Activation = value?.Value ?? GyroActivation.Always);

    partial void OnSelectedGyroButtonChanged(Choice<string>? value) => EditGyro(g => g.Button = value?.Value ?? "L2");

    partial void OnGyroSensitivityChanged(double value)
    {
        OnPropertyChanged(nameof(GyroSensitivityText));
        EditGyro(g => g.Sensitivity = Math.Round(value));
    }

    partial void OnGyroAccelerationChanged(double value)
    {
        OnPropertyChanged(nameof(GyroAccelerationText));
        EditGyro(g => g.Acceleration = Math.Round(value, 1));
    }

    partial void OnGyroDeadZoneChanged(double value)
    {
        OnPropertyChanged(nameof(GyroDeadZoneText));
        EditGyro(g => g.DeadZone = Math.Round(value, 1));
    }

    partial void OnGyroInvertXChanged(bool value) => EditGyro(g => g.InvertX = value);

    partial void OnGyroInvertYChanged(bool value) => EditGyro(g => g.InvertY = value);

    private void EditGyro(Action<GyroMapping> change)
    {
        if (_syncing || Selected is not { IsGyro: true }) return;
        change(_working.Gyro);
        Changed();
        RaiseEditorFlags();
    }

    /// <summary>The window's live frame: shows how fast the controller turns, so the dead zone can be set by feel.</summary>
    public void ShowGyro(in ControllerState s)
    {
        if (!IsGyro) return;
        var speed = MathF.Sqrt(s.Gyro.X * s.Gyro.X + s.Gyro.Y * s.Gyro.Y);
        GyroNowText = Loc.F("Mapping.GyroNow", speed.ToString("0.0", System.Globalization.CultureInfo.CurrentCulture));
    }

    // ── Touchpad edits ─────────────────────────────────────────────────────

    partial void OnSelectedTouchModeChanged(Choice<TouchpadMode>? value) => EditTouch(t => t.Mode = value?.Value ?? TouchpadMode.Default);

    partial void OnSelectedZoneLayoutChanged(Choice<TouchZoneLayout>? value) => EditTouch(t => t.Layout = value?.Value ?? TouchZoneLayout.Halves);

    partial void OnTouchSensitivityChanged(double value)
    {
        OnPropertyChanged(nameof(TouchSensitivityText));
        EditTouch(t => t.Sensitivity = Math.Round(value, 2));
    }

    private void EditTouch(Action<TouchpadMapping> change)
    {
        if (_syncing || Selected is not { IsTouch: true }) return;
        change(_working.Touchpad);
        ControlsView.Refresh();
        Changed();
        RaiseEditorFlags();
    }

    // ── Macro edits ────────────────────────────────────────────────────────

    private static string NewMacroId() => "m-" + Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(3));

    private Macro? CurrentMacro => SelectedMacro is { } c ? _working.Macros.FirstOrDefault(m => m.Id == c.Value) : null;

    partial void OnSelectedMacroChanged(Choice<string>? value)
    {
        if (_syncing) return;
        EditButton(m => m.Macro = value?.Value);
        LoadMacro();
        RaiseEditorFlags();
    }

    private void LoadMacro()
    {
        var wasSyncing = _syncing;
        _syncing = true;
        var macro = CurrentMacro;
        MacroName = macro?.Name ?? "";
        MacroRepeat = macro?.RepeatWhileHeld ?? false;
        MacroSteps = macro is null ? [] : [.. macro.Steps.Select(s => new MacroStepItem(s, MacroChanged))];
        _syncing = wasSyncing;
    }

    private void MacroChanged()
    {
        if (!_syncing) Changed();
    }

    /// <summary>A new, empty macro for the selected control (it starts recording at once).</summary>
    [RelayCommand]
    private void NewMacro()
    {
        var macro = new Macro { Id = NewMacroId(), Name = Loc.F("Mapping.MacroName", _working.Macros.Count + 1) };
        _working.Macros.Add(macro);
        EditButton(m =>
        {
            m.Action = MapAction.Macro;
            m.Macro = macro.Id;
        });
        LoadEditor();
        StartRecording();
    }

    [RelayCommand]
    private void DeleteMacro()
    {
        if (CurrentMacro is not { } macro) return;
        _working.Macros.Remove(macro);
        // Controls that played it do what they do on the controller again.
        foreach (var table in (Dictionary<string, ButtonMapping>[])[_working.Buttons, _working.Touchpad.Zones])
            foreach (var key in table.Where(p => p.Value?.Macro == macro.Id).Select(p => p.Key).ToList()) table.Remove(key);
        Changed();
        LoadEditor();
    }

    partial void OnMacroNameChanged(string value)
    {
        if (_syncing || CurrentMacro is not { } macro) return;
        macro.Name = value.Trim();
        Changed();
    }

    partial void OnMacroRepeatChanged(bool value)
    {
        if (_syncing || CurrentMacro is not { } macro) return;
        macro.RepeatWhileHeld = value;
        Changed();
    }

    [RelayCommand]
    private void ToggleRecording()
    {
        if (Recording) Recording = false;
        else StartRecording();
    }

    private void StartRecording()
    {
        _lastRecordMs = null;
        _recordedDown.Clear();
        Recording = true;
    }

    /// <summary>A key pressed or let go while recording, with the time since the previous one as a pause.</summary>
    public void RecordKey(string key, bool down, long ms)
    {
        if (!Recording || CurrentMacro is not { } macro) return;
        // Esc ends the recording and is not part of it: the way out without a mouse.
        if (key == "Escape")
        {
            if (down) Recording = false;
            return;
        }
        // Let go of a key pressed before recording began (Enter on "New macro"): not part of the macro.
        if (!down && !_recordedDown.Remove(key)) return;
        if (macro.Steps.Count >= Macro.MaxSteps - 1) return;
        if (down) _recordedDown.Add(key);
        if (_lastRecordMs is { } last && ms - last >= 5) macro.Steps.Add(new MacroStep { Kind = MacroStepKind.Wait, Ms = (int)Math.Min(ms - last, 10_000) });
        _lastRecordMs = ms;
        macro.Steps.Add(new MacroStep { Kind = down ? MacroStepKind.KeyDown : MacroStepKind.KeyUp, Key = key });
        Changed();
        LoadMacro();
    }

    [RelayCommand]
    private void AddWait() => AddSteps(new MacroStep { Kind = MacroStepKind.Wait, Ms = 100 });

    [RelayCommand]
    private void AddKeyPress(Choice<string>? key)
    {
        if (key is null) return;
        AddSteps(new MacroStep { Kind = MacroStepKind.KeyDown, Key = key.Value }, new MacroStep { Kind = MacroStepKind.Wait, Ms = 30 },
            new MacroStep { Kind = MacroStepKind.KeyUp, Key = key.Value });
    }

    [RelayCommand]
    private void AddPadPress(Choice<Buttons>? button)
    {
        if (button is null) return;
        var name = button.Value.ToString();
        AddSteps(new MacroStep { Kind = MacroStepKind.PadDown, Button = name }, new MacroStep { Kind = MacroStepKind.Wait, Ms = 50 },
            new MacroStep { Kind = MacroStepKind.PadUp, Button = name });
    }

    [RelayCommand]
    private void AddClick(Choice<MouseAction>? mouse)
    {
        if (mouse is null) return;
        if (mouse.Value is MouseAction.WheelUp or MouseAction.WheelDown)
            AddSteps(new MacroStep { Kind = MacroStepKind.Wheel, Mouse = mouse.Value });
        else
            AddSteps(new MacroStep { Kind = MacroStepKind.MouseDown, Mouse = mouse.Value }, new MacroStep { Kind = MacroStepKind.Wait, Ms = 30 },
                new MacroStep { Kind = MacroStepKind.MouseUp, Mouse = mouse.Value });
    }

    private void AddSteps(params MacroStep[] steps)
    {
        if (CurrentMacro is not { } macro || macro.Steps.Count + steps.Length > Macro.MaxSteps) return;
        macro.Steps.AddRange(steps);
        Changed();
        LoadMacro();
    }

    [RelayCommand]
    private void RemoveStep(MacroStepItem item)
    {
        if (CurrentMacro is not { } macro) return;
        macro.Steps.Remove(item.Step);
        Changed();
        LoadMacro();
    }

    [RelayCommand]
    private void MoveStepUp(MacroStepItem item) => MoveStep(item, -1);

    [RelayCommand]
    private void MoveStepDown(MacroStepItem item) => MoveStep(item, 1);

    private void MoveStep(MacroStepItem item, int by)
    {
        if (CurrentMacro is not { } macro) return;
        var i = macro.Steps.IndexOf(item.Step);
        var j = i + by;
        if (i < 0 || j < 0 || j >= macro.Steps.Count) return;
        (macro.Steps[i], macro.Steps[j]) = (macro.Steps[j], macro.Steps[i]);
        Changed();
        LoadMacro();
    }

    /// <summary>A button by the name games will see: Xbox letters for Xbox 360, PlayStation names otherwise.</summary>
    public static string TargetName(Buttons b, EmulationMode mode)
    {
        if (mode == EmulationMode.Xbox360)
        {
            return b switch
            {
                Buttons.Cross => "A",
                Buttons.Circle => "B",
                Buttons.Square => "X",
                Buttons.Triangle => "Y",
                Buttons.L1 => "LB",
                Buttons.R1 => "RB",
                Buttons.L2 => "LT",
                Buttons.R2 => "RT",
                Buttons.L3 => "LS",
                Buttons.R3 => "RS",
                Buttons.Create => "Back",
                Buttons.Options => "Start",
                Buttons.PS => "Guide",
                _ => Loc.T($"Control.{b}"),
            };
        }
        if (mode == EmulationMode.DualShock4 && b == Buttons.Create) return "Share";
        return Loc.T($"Control.{b}");
    }

    private static bool IsDefault(StickMapping s) => s == new StickMapping();

    private static bool IsDefault(TriggerMapping t) => t == new TriggerMapping();

    /// <summary>Saves an edit that is still waiting (page closed, app exit).</summary>
    public void FlushPending()
    {
        if (_save.IsEnabled) Flush();
    }

    public void Dispose() => FlushPending();
}
