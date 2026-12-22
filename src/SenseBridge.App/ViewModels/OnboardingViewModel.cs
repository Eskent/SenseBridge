using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SenseBridge.App.Localization;
using SenseBridge.App.Services;
using SenseBridge.Profiles;
using SenseBridge.Settings;
using SenseBridge.Virtual;

namespace SenseBridge.App.ViewModels;

/// <summary>
/// First-run onboarding (SPEC §8.8): welcome → connect the controller (detected automatically) → drivers (explained,
/// installed from Phase 4, skippable) → default mode → done. Shown once; Settings can show it again.
/// </summary>
public sealed partial class OnboardingViewModel : ObservableObject
{
    public const int StepCount = 5;
    private readonly SettingsStore _settings;
    private readonly ProfileLibrary _profiles;

    public OnboardingViewModel(SettingsStore settings, ShellViewModel shell, ProfileLibrary profiles)
    {
        _settings = settings;
        _profiles = profiles;
        Shell = shell;
        Loc.Changed += () => OnPropertyChanged(nameof(NextText));
        shell.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ShellViewModel.HasDevice)) OnPropertyChanged(nameof(ControllerFound));
        };
    }

    public ShellViewModel Shell { get; }
    public bool ControllerFound => Shell.HasDevice;

    /// <summary>Raised when onboarding should close.</summary>
    public event Action? Finished;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFirst), nameof(IsLast), nameof(NextText))]
    private int _step;

    [ObservableProperty] private bool _isOpen;

    /// <summary>What games see by default: the default profile's choice, saved when onboarding ends.</summary>
    public IReadOnlyList<EmulationModeOption> Modes { get; } =
        [new(EmulationMode.Off), new(EmulationMode.Xbox360), new(EmulationMode.DualShock4), new(EmulationMode.DualSense)];

    [ObservableProperty] private EmulationModeOption? _selectedMode;

    public bool IsFirst => Step == 0;
    public bool IsLast => Step == StepCount - 1;
    public string NextText => Step switch
    {
        0 => Loc.T("Onboarding.GetStarted"),
        StepCount - 1 => Loc.T("Onboarding.OpenApp"),
        _ => Loc.T("Onboarding.Next"),
    };

    public void Open()
    {
        Step = 0;
        var current = _profiles.Get(Profile.DefaultId).Profile.Emulation;
        SelectedMode = Modes.FirstOrDefault(m => m.Mode == current) ?? Modes[0];
        IsOpen = true;
    }

    [RelayCommand]
    private void Next()
    {
        if (IsLast)
        {
            Finish();
            return;
        }
        Step++;
    }

    [RelayCommand]
    private void Back()
    {
        if (Step > 0) Step--;
    }

    [RelayCommand]
    private void Skip() => Finish();

    private void Finish()
    {
        IsOpen = false;
        // Applied at the end, so a missing driver is explained in the window and not behind the onboarding.
        if (SelectedMode is { } mode && _profiles.Get(Profile.DefaultId).Profile.Emulation != mode.Mode)
            _profiles.Edit(Profile.DefaultId, p => p.Emulation = mode.Mode, retryEmulation: _profiles.ActiveId == Profile.DefaultId);
        if (!_settings.Current.General.OnboardingDone)
            _settings.Update(s => s with { General = s.General with { OnboardingDone = true } });
        Finished?.Invoke();
    }
}
