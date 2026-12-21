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

    [ObservableProperty] private string _summary = "";
    [ObservableProperty] private bool _isChanged;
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
            new("FnLeft", "Edge"), new("FnRight", "Edge"), new("PaddleLeft", "Edge"), new("PaddleRight", "Edge"),
        ];
        var view = CollectionViewSource.GetDefaultView(Controls);
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(ControlItem.GroupKey)));
        ControlsView = view;

        Actions =
        [
            new(MapAction.Default, () => Loc.T("Mapping.Action.Default")),
            new(MapAction.Gamepad, () => Loc.T("Mapping.Action.Gamepad")),
            new(MapAction.Keys, () => Loc.T("Mapping.Action.Keys")),
            new(MapAction.Mouse, () => Loc.T("Mapping.Action.Mouse")),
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

    public bool IsButton => Selected is { IsStick: false };
    public bool IsStick => Selected is { IsStick: true };
    public bool IsTrigger => Selected is { IsTrigger: true };
    public bool ShowsTargets => IsButton && SelectedAction?.Value == MapAction.Gamepad;
    public bool ShowsKeys => IsButton && SelectedAction?.Value == MapAction.Keys;
    public bool ShowsMouse => IsButton && SelectedAction?.Value == MapAction.Mouse;
    public bool ShowsProfile => IsButton && SelectedAction?.Value == MapAction.Profile;
    public bool ShowsActivation => IsButton && SelectedAction?.Value is MapAction.Gamepad or MapAction.Keys or MapAction.Mouse or MapAction.Profile;
    public bool ShowsMouseSpeed => IsStick && SelectedStickOutput?.Value == StickOutput.Mouse;
    public bool ShowsGamepadNote => EmulationOff && ((ShowsTargets) || (IsStick && SelectedStickOutput?.Value is StickOutput.LeftStick or StickOutput.RightStick or StickOutput.Dpad));
    public bool ShowsAdminNote => ShowsKeys || ShowsMouse || (IsStick && SelectedStickOutput?.Value == StickOutput.Mouse);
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

            if (Selected is { IsStick: false } button)
            {
                var m = Mapping(button.Key);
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
                     nameof(ShowsAdminNote), nameof(HasNoOtherProfiles), nameof(StickPressKey), nameof(PressPointText)])
            OnPropertyChanged(name);
    }

    private static IReadOnlyList<Choice<Activation>> ActivationChoices(MapAction action) => action == MapAction.Profile
        ? [new(Activation.Hold, () => Loc.T("Mapping.Activation.WhileHeld")), new(Activation.Toggle, () => Loc.T("Mapping.Activation.Switch"))]
        : [new(Activation.Hold, () => Loc.T("Mapping.Activation.Hold")), new(Activation.Toggle, () => Loc.T("Mapping.Activation.Toggle"))];

    // ── Button edits ───────────────────────────────────────────────────────

    partial void OnSelectedActionChanged(Choice<MapAction>? value)
    {
        if (_syncing || value is null || Selected is not { IsStick: false } button) return;
        var m = Mapping(button.Key);
        m.Action = value.Value;
        // Sensible starting points, so a new action does something at once.
        if (value.Value == MapAction.Gamepad && m.Button is null) m.Button = button.Key == nameof(Buttons.Touchpad) ? nameof(Buttons.Create) : button.Key;
        if (value.Value == MapAction.Mouse) m.Mouse ??= MouseAction.Left;
        if (value.Value == MapAction.Profile && ProfileTargets.Count > 0) m.Profile ??= ProfileTargets[0].Value;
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
        if (key is null || Selected is not { IsStick: false } button) return;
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
        if (_syncing || Selected is not { IsStick: false } button) return;
        var m = Mapping(button.Key);
        change(m);
        Store(button.Key, m);
        RaiseEditorFlags();
    }

    private void Store(string key, ButtonMapping m)
    {
        if (m.Action == MapAction.Default) _working.Buttons.Remove(key);
        else _working.Buttons[key] = m;
        Changed();
    }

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
            default:
                _working.Buttons.Remove(item.Key);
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
        Changed();
        LoadEditor();
    }

    [RelayCommand]
    private void OpenEmulation() => Shell.Navigate("virtual");

    // ── Profile data ───────────────────────────────────────────────────────

    private ButtonMapping Mapping(string key) =>
        _working.Buttons.TryGetValue(key, out var m) && m is not null ? m with { Keys = m.Keys?.ToList() } : new ButtonMapping();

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
            c.IsChanged = c.IsStick ? !IsDefault(Stick(c.Key)) : _working.Buttons.ContainsKey(c.Key) || (c.IsTrigger && !IsDefault(Trigger(c.Key)));
            if (c.IsChanged) changed.Add(c.Key);
        }
        ChangedKeys = changed;
    }

    private void RefreshHeader()
    {
        ProfileName = ProfileLibrary.NameOf(_profileId, _working);
        Subtitle = Loc.F("Mapping.Subtitle", ProfileName);
        UpdateEmulationNote();
    }

    private void UpdateEmulationNote()
    {
        EmulationOff = _working.Emulation == EmulationMode.Off;
        OnPropertyChanged(nameof(ShowsGamepadNote));
    }

    private string Summary(ControlItem c)
    {
        if (c.IsStick)
        {
            var s = Stick(c.Key);
            var text = Loc.T($"Mapping.Stick.{s.Output}");
            return s.DeadZone > 0 || s.OuterDeadZone > 0 || s.Curve != 1 || s.InvertX || s.InvertY ? Loc.F("Mapping.Tuned", text) : text;
        }
        var m = _working.Buttons.TryGetValue(c.Key, out var b) && b is not null ? b : new ButtonMapping();
        var summary = m.Action switch
        {
            MapAction.Gamepad when Enum.TryParse<Buttons>(m.Button, out var t) => "→ " + TargetName(t, _working.Emulation),
            MapAction.Keys => string.Join(" + ", (m.Keys ?? []).Select(KeyCatalog.Caption)),
            MapAction.Mouse when m.Mouse is { } mouse => Loc.T($"Mapping.Mouse.{mouse}"),
            MapAction.Profile => Loc.F("Mapping.ToProfile", _profiles.Exists(m.Profile ?? "") ? _profiles.Get(m.Profile!).Name : "?"),
            MapAction.Disabled => Loc.T("Mapping.Action.Disabled"),
            _ => _working.Emulation == EmulationMode.Off || c.Key is "Touchpad" or "Mute" || c.Key.StartsWith("Fn", StringComparison.Ordinal) ||
                 c.Key.StartsWith("Paddle", StringComparison.Ordinal)
                ? Loc.T("Mapping.Unchanged")
                : TargetName(Enum.Parse<Buttons>(c.Key), _working.Emulation),
        };
        if (m.Action is MapAction.Gamepad or MapAction.Keys or MapAction.Mouse && m.Activation == Activation.Toggle)
            summary = Loc.F("Mapping.AsToggle", summary);
        if (c.IsTrigger && !IsDefault(Trigger(c.Key))) summary = Loc.F("Mapping.Tuned", summary);
        return summary;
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
