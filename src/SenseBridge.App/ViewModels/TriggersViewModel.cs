using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SenseBridge.App.Localization;
using SenseBridge.App.Services;
using SenseBridge.Profiles;

namespace SenseBridge.App.ViewModels;

/// <summary>A ready-made effect: a mode and its values.</summary>
public sealed class TriggerPreset(string id, string mode, int[] values) : LocalizedObject
{
    public string Id { get; } = id;
    public string Mode { get; } = mode;
    public int[] Values { get; } = values;
    public string Name => Loc.T($"Triggers.Preset.{Id}");
}

/// <summary>One trigger on the page: its editor, the live pull, presets.</summary>
public sealed partial class TriggerSlot(string name, TriggerEditorViewModel editor, IReadOnlyList<TriggerPreset> presets) : ObservableObject
{
    public string Name { get; } = name;
    public TriggerEditorViewModel Editor { get; } = editor;
    public IReadOnlyList<TriggerPreset> Presets { get; } = presets;

    /// <summary>How far the trigger is pulled now, 0–1 (the live preview).</summary>
    [ObservableProperty] private double _pull;

    [RelayCommand]
    private void ApplyPreset(TriggerPreset preset)
    {
        Editor.Load(preset.Mode, preset.Values);
        Applied?.Invoke();
    }

    /// <summary>A preset replaced the effect (the editor's own changes raise its EffectChanged).</summary>
    public event Action? Applied;
}

/// <summary>
/// Triggers page (SPEC §8.5 item 2, §10.5): L2 and R2 side by side, each with its effect drawn along the travel, the
/// trigger's live position, the modes and their parameters, and presets. Effects belong to the active profile: the
/// host keeps them on the controller while no game or the Lab sets one of its own. Saved after a short pause.
/// </summary>
public sealed partial class TriggersViewModel : ObservableObject, IDisposable
{
    private readonly ProfileLibrary _profiles;
    private readonly DispatcherTimer _save = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private string _profileId;

    public TriggersViewModel(ProfileLibrary profiles)
    {
        _profiles = profiles;
        L2 = new TriggerSlot("L2", new TriggerEditorViewModel("L2"), Presets);
        R2 = new TriggerSlot("R2", new TriggerEditorViewModel("R2"), Presets);
        foreach (var slot in (TriggerSlot[])[L2, R2])
        {
            slot.Editor.EffectChanged += Changed;
            slot.Applied += Changed;
        }
        _save.Tick += (_, _) =>
        {
            _save.Stop();
            Save();
        };
        var active = profiles.Active;
        _profileId = active.Id;
        ProfileName = active.Name;
        Load(active.Profile.AdaptiveTriggers);
        profiles.Changed += OnProfilesChanged;
        Loc.Changed += () => ProfileName = _profiles.Get(_profileId).Name;
    }

    public TriggerSlot L2 { get; }
    public TriggerSlot R2 { get; }

    public static IReadOnlyList<TriggerPreset> Presets { get; } =
    [
        new("none", "off", []),
        new("light", "feedback", [2, 3]),
        new("heavy", "feedback", [1, 7]),
        new("pistol", "weapon", [3, 6, 6]),
        new("bow", "bow", [1, 6, 5, 8]),
        new("brake", "slope", [0, 9, 1, 8]),
        new("engine", "vibration", [0, 3, 40]),
        new("machinegun", "machine", [2, 9, 3, 7, 9, 6]),
        new("galloping", "galloping", [0, 9, 2, 4, 20]),
    ];

    [ObservableProperty] private string _profileName = "";

    public string ProfileText => Loc.F("Triggers.ForProfile", ProfileName);

    partial void OnProfileNameChanged(string value) => OnPropertyChanged(nameof(ProfileText));

    /// <summary>Called by the page each frame with the controller's trigger positions (0–255).</summary>
    public void Render(byte l2, byte r2)
    {
        L2.Pull = l2 / 255.0;
        R2.Pull = r2 / 255.0;
    }

    private void OnProfilesChanged()
    {
        var active = _profiles.Active;
        ProfileName = active.Name;
        if (active.Id == _profileId) return;
        if (_save.IsEnabled)
        {
            _save.Stop();
            Save();
        }
        _profileId = active.Id;
        Load(active.Profile.AdaptiveTriggers);
    }

    private void Load(AdaptiveTriggerSettings s)
    {
        L2.Editor.Load(s.L2?.Mode, s.L2?.Values);
        R2.Editor.Load(s.R2?.Mode, s.R2?.Values);
    }

    private void Changed()
    {
        _save.Stop();
        _save.Start();
    }

    private static TriggerEffectSettings? Current(TriggerEditorViewModel e) =>
        e.SelectedMode.Id == "off" ? null : new TriggerEffectSettings { Mode = e.SelectedMode.Id, Values = [.. e.Values] };

    private void Save()
    {
        var triggers = new AdaptiveTriggerSettings { L2 = Current(L2.Editor), R2 = Current(R2.Editor) };
        if (_profiles.Exists(_profileId)) _profiles.Edit(_profileId, p => p.AdaptiveTriggers = triggers);
    }

    public void Dispose()
    {
        if (!_save.IsEnabled) return;
        _save.Stop();
        Save();
    }
}
