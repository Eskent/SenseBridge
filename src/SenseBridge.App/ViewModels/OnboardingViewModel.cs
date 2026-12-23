using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SenseBridge.App.Localization;
using SenseBridge.App.Services;
using SenseBridge.Profiles;
using SenseBridge.Protocol;
using SenseBridge.Settings;
using SenseBridge.Virtual;

namespace SenseBridge.App.ViewModels;

/// <summary>What the controller is for, asked on the first run.</summary>
public enum OnboardingPurpose
{
    DualSenseGames,
    XboxGames,
    Sound,
    Lights,
}

/// <summary>A purpose card on the first run.</summary>
public sealed partial class PurposeOption(OnboardingPurpose purpose, Action<PurposeOption> chosen) : LocalizedObject
{
    public OnboardingPurpose Purpose { get; } = purpose;
    public string Name => Purpose switch
    {
        OnboardingPurpose.DualSenseGames => Loc.T("Onboarding.Purpose.DualSenseGames"),
        OnboardingPurpose.XboxGames => Loc.T("Onboarding.Purpose.XboxGames"),
        OnboardingPurpose.Sound => Loc.T("Onboarding.Purpose.Sound"),
        _ => Loc.T("Onboarding.Purpose.Lights"),
    };

    public string Text => Purpose switch
    {
        OnboardingPurpose.DualSenseGames => Loc.T("Onboarding.Purpose.DualSenseGamesText"),
        OnboardingPurpose.XboxGames => Loc.T("Onboarding.Purpose.XboxGamesText"),
        OnboardingPurpose.Sound => Loc.T("Onboarding.Purpose.SoundText"),
        _ => Loc.T("Onboarding.Purpose.LightsText"),
    };

    [ObservableProperty] private bool _isSelected;

    partial void OnIsSelectedChanged(bool value)
    {
        if (value) chosen(this);
    }
}

/// <summary>
/// First run (SPEC §8.8, stage 2): welcome → connect the controller (found by itself) → what it is for → the drivers,
/// only when that needs emulation → done, with starting with Windows offered (off by default). The purpose sets what
/// games see in the default profile and which page opens at the end. Shown once; Settings can show it again.
/// </summary>
public sealed partial class OnboardingViewModel : ObservableObject
{
    public const int StepCount = 5;
    private const int PurposeStep = 2, DriversStep = 3;
    private readonly SettingsStore _settings;
    private readonly ProfileLibrary _profiles;
    private readonly SettingsViewModel _settingsVm;

    public OnboardingViewModel(SettingsStore settings, ShellViewModel shell, ProfileLibrary profiles, SettingsViewModel settingsVm)
    {
        _settings = settings;
        _profiles = profiles;
        _settingsVm = settingsVm;
        Shell = shell;
        Purposes = [.. Enum.GetValues<OnboardingPurpose>().Select(p => new PurposeOption(p, Choose))];
        Loc.Changed += () =>
        {
            OnPropertyChanged(nameof(NextText));
            OnPropertyChanged(nameof(ResultText));
        };
        shell.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not (nameof(ShellViewModel.HasDevice) or nameof(ShellViewModel.SelectedDevice))) return;
            OnPropertyChanged(nameof(ControllerFound));
            OnPropertyChanged(nameof(ResultText)); // a DualSense over Bluetooth wants the virtual one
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

    public IReadOnlyList<PurposeOption> Purposes { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ResultText))]
    private PurposeOption? _purpose;

    /// <summary>Starting with Windows, offered at the end: off unless the user ticks it.</summary>
    [ObservableProperty] private bool _startWithWindows;

    /// <summary>Whether this copy can start with Windows (not the demo, not a test copy, not blocked in Task Manager).</summary>
    public bool AutostartAvailable => _settingsVm.AutostartAvailable && !_settingsVm.AutostartOn;

    public bool IsFirst => Step == 0;
    public bool IsLast => Step == StepCount - 1;
    public string NextText => Step switch
    {
        0 => Loc.T("Onboarding.GetStarted"),
        StepCount - 1 => Loc.T("Onboarding.OpenApp"),
        _ => Loc.T("Onboarding.Next"),
    };

    /// <summary>What games will see by default for the chosen purpose; null keeps what the default profile has.</summary>
    public EmulationMode? Mode => Purpose?.Purpose switch
    {
        // Over the cable a game sees the real DualSense with everything; over Bluetooth it needs the virtual one.
        OnboardingPurpose.DualSenseGames => Shell.SelectedDevice?.Session.Transport == Transport.Bluetooth ? EmulationMode.DualSense : EmulationMode.Off,
        OnboardingPurpose.XboxGames => EmulationMode.Xbox360,
        OnboardingPurpose.Sound or OnboardingPurpose.Lights => EmulationMode.Off,
        _ => null,
    };

    /// <summary>"Games see … You can change it on the Emulation page."</summary>
    public string? ResultText => Mode switch
    {
        null => null,
        EmulationMode.Off => Loc.F("Onboarding.PurposeResult", Loc.T("Emulation.StatusOff")),
        { } m => Loc.F("Onboarding.PurposeResult", Loc.F("Emulation.StatusOn", Loc.T($"Emulation.Device.{m}"))),
    };

    private bool NeedsDrivers => Mode is { } m && m != EmulationMode.Off;

    public void Open()
    {
        Step = 0;
        foreach (var p in Purposes) p.IsSelected = false;
        Purpose = null;
        StartWithWindows = false;
        OnPropertyChanged(nameof(AutostartAvailable));
        IsOpen = true;
    }

    private void Choose(PurposeOption option)
    {
        foreach (var p in Purposes)
            if (!ReferenceEquals(p, option)) p.IsSelected = false;
        Purpose = option;
    }

    [RelayCommand]
    private void Next()
    {
        if (IsLast)
        {
            Finish();
            return;
        }
        // The drivers matter only to a purpose that needs emulation.
        Step = Step == PurposeStep && !NeedsDrivers ? DriversStep + 1 : Step + 1;
        if (IsLast) OnPropertyChanged(nameof(AutostartAvailable));
    }

    [RelayCommand]
    private void Back()
    {
        if (Step == 0) return;
        Step = Step == DriversStep + 1 && !NeedsDrivers ? PurposeStep : Step - 1;
    }

    [RelayCommand]
    private void Skip() => Finish();

    private void Finish()
    {
        IsOpen = false;
        // Applied at the end, so a missing driver is explained in the window and not behind the onboarding.
        if (Mode is { } mode && _profiles.Get(Profile.DefaultId).Profile.Emulation != mode)
            _profiles.Edit(Profile.DefaultId, p => p.Emulation = mode, retryEmulation: _profiles.ActiveId == Profile.DefaultId);
        if (StartWithWindows && AutostartAvailable) _settingsVm.AutostartOn = true;
        if (!_settings.Current.General.OnboardingDone)
            _settings.Update(s => s with { General = s.General with { OnboardingDone = true } });
        Finished?.Invoke();
        // The page for what the controller is for.
        var page = Purpose?.Purpose switch
        {
            OnboardingPurpose.DualSenseGames or OnboardingPurpose.XboxGames when NeedsDrivers => "virtual",
            OnboardingPurpose.Sound => "haptics",
            OnboardingPurpose.Lights => "lighting",
            _ => null,
        };
        if (page is not null) Shell.Navigate(page);
    }
}
