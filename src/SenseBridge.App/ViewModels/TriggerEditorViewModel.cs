using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using SenseBridge.App.Localization;
using SenseBridge.Protocol;

namespace SenseBridge.App.ViewModels;

public sealed partial class TriggerParamViewModel(TriggerParam param, Action changed) : ObservableObject
{
    public string Name => param.Name;
    public int Min => param.Min;
    public int Max => param.Max;

    [ObservableProperty]
    private double _value = param.Default;

    partial void OnValueChanged(double value) => changed();

    /// <summary>Re-reads the localized name after a language change.</summary>
    public void RefreshName() => OnPropertyChanged(nameof(Name));
}

/// <summary>One zone of a trigger's travel as the force chart draws it: a bar of resistance or of vibration.</summary>
public sealed partial class TriggerZoneItem : ObservableObject
{
    /// <summary>Bar height for resistance (0 when the zone vibrates), 0–1.</summary>
    [ObservableProperty] private double _solid;

    /// <summary>Bar height for vibration, 0–1.</summary>
    [ObservableProperty] private double _vibration;
}

/// <summary>Mode + parameters for one trigger; produces the 11-byte effect block.</summary>
public sealed partial class TriggerEditorViewModel : ObservableObject
{
    private bool _loading;

    public TriggerEditorViewModel(string name)
    {
        Name = name;
        for (var i = 0; i < 10; i++) Zones.Add(new TriggerZoneItem());
        _selectedMode = TriggerMode.All[0];
        Loc.Changed += () =>
        {
            foreach (var p in Parameters) p.RefreshName();
        };
        Rebuild();
    }

    public string Name { get; }
    public IReadOnlyList<TriggerMode> Modes { get; } = TriggerMode.All;
    public ObservableCollection<TriggerParamViewModel> Parameters { get; } = [];

    /// <summary>The effect along the travel, zone 0 (released) to 9 (pulled fully).</summary>
    public ObservableCollection<TriggerZoneItem> Zones { get; } = [];

    /// <summary>The parameter values as the profile stores them.</summary>
    public int[] Values => [.. Parameters.Select(p => (int)Math.Round(p.Value))];
    public TriggerEffect Effect { get; private set; } = TriggerEffect.Off;

    /// <summary>Raised when <see cref="Effect"/> changed because the user edited something.</summary>
    public event Action? EffectChanged;

    [ObservableProperty]
    private TriggerMode _selectedMode;

    [ObservableProperty]
    private string _bytesText = "";

    partial void OnSelectedModeChanged(TriggerMode value) => Rebuild();

    private void Rebuild()
    {
        _loading = true;
        Parameters.Clear();
        foreach (var p in SelectedMode.Params) Parameters.Add(new TriggerParamViewModel(p, Apply));
        _loading = false;
        Apply();
    }

    private void Apply()
    {
        if (_loading) return;
        var values = Values;
        var zones = SelectedMode.Def.Zones(values);
        for (var i = 0; i < Zones.Count && i < zones.Length; i++)
        {
            Zones[i].Solid = zones[i].Vibrates ? 0 : zones[i].Force;
            Zones[i].Vibration = zones[i].Vibrates ? zones[i].Force : 0;
        }
        var effect = TriggerEffect.Off;
        if (!SelectedMode.Build(ref effect, values))
        {
            BytesText = Loc.T("Trigger.Invalid");
            return;
        }
        Effect = effect;
        BytesText = Hex(effect);
        if (!_silent) EffectChanged?.Invoke();
    }

    private bool _silent;

    /// <summary>Shows a stored effect (a profile's) without raising <see cref="EffectChanged"/>. Unknown modes show as off.</summary>
    public void Load(string? mode, IReadOnlyList<int>? values)
    {
        _silent = true;
        SelectedMode = Modes.FirstOrDefault(m => m.Id == mode) ?? Modes[0];
        Rebuild();
        _loading = true;
        for (var i = 0; i < Parameters.Count && values is not null && i < values.Count; i++)
            Parameters[i].Value = Math.Clamp(values[i], Parameters[i].Min, Parameters[i].Max);
        _loading = false;
        Apply();
        _silent = false;
    }

    /// <summary>Shows an effect that came from the controller state without raising <see cref="EffectChanged"/>.</summary>
    public void ShowExisting(in TriggerEffect effect)
    {
        Effect = effect;
        BytesText = Hex(effect);
    }

    public void Reset() => SelectedMode = TriggerMode.All[0];

    private static string Hex(in TriggerEffect e) =>
        string.Join(' ', ((ReadOnlySpan<byte>)e).ToArray().Select(b => b.ToString("X2", CultureInfo.InvariantCulture)));
}
