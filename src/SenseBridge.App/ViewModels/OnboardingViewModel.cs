using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SenseBridge.App.Localization;
using SenseBridge.Settings;

namespace SenseBridge.App.ViewModels;

/// <summary>
/// First-run onboarding (SPEC §8.8): welcome → connect the controller (detected automatically) → drivers (explained,
/// installed from Phase 4, skippable) → default mode → done. Shown once; Settings can show it again.
/// </summary>
public sealed partial class OnboardingViewModel : ObservableObject
{
    public const int StepCount = 5;
    private readonly SettingsStore _settings;

    public OnboardingViewModel(SettingsStore settings, ShellViewModel shell)
    {
        _settings = settings;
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
        if (!_settings.Current.General.OnboardingDone)
            _settings.Update(s => s with { General = s.General with { OnboardingDone = true } });
        Finished?.Invoke();
    }
}
