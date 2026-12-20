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

/// <summary>Mode + parameters for one trigger; produces the 11-byte effect block.</summary>
public sealed partial class TriggerEditorViewModel : ObservableObject
{
    private bool _loading;

    public TriggerEditorViewModel(string name)
    {
        Name = name;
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
        var values = Parameters.Select(p => (int)Math.Round(p.Value)).ToArray();
        var effect = TriggerEffect.Off;
        if (!SelectedMode.Build(ref effect, values))
        {
            BytesText = Loc.T("Trigger.Invalid");
            return;
        }
        Effect = effect;
        BytesText = Hex(effect);
        EffectChanged?.Invoke();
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
