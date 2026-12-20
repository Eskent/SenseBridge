using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SenseBridge.App.Services;
using SenseBridge.Diagnostics;
using SenseBridge.Logging;
using SenseBridge.Settings;

namespace SenseBridge.App.ViewModels;

public sealed record LicenseEntry(string Name, string License, string Use);

/// <summary>Settings page (SPEC §8.5 item 10). Each switch saves at once; host-side settings are reloaded by the host.</summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly SettingsStore _settings;
    private readonly HostClient _host;
    private bool _loading;

    public SettingsViewModel(SettingsStore settings, HostClient host, ShellViewModel shell)
    {
        _settings = settings;
        _host = host;
        Shell = shell;
        _loading = true;
        var s = settings.Current;
        CloseToTray = s.General.CloseToTray;
        WhiteBody = s.Appearance.BodyColor == "white";
        FixedAccent = s.Appearance.FixedAccent;
        ReduceMotion = s.Appearance.ReduceMotion;
        Transparency = s.Appearance.Transparency;
        GyroTilt = s.Appearance.GyroTilt;
        MaskPersonalData = s.Privacy.MaskPersonalData;
        PerformanceOverlay = s.Developer.PerformanceOverlay;
        _loading = false;
        Drivers = DriverCheck.Run();
        DataFolder = AppLog.Masker.Mask(AppLog.DataDirectory);
        SettingsFolder = AppLog.Masker.Mask(settings.Directory);
    }

    public ShellViewModel Shell { get; }
    public IReadOnlyList<DriverStatus> Drivers { get; }
    public string DataFolder { get; }
    public string SettingsFolder { get; }
    public string Version => Shell.VersionText;

    /// <summary>Raised when an appearance option changed so the window can apply it at once.</summary>
    public event Action? AppearanceChanged;

    /// <summary>Raised when the performance overlay switch changed.</summary>
    public event Action<bool>? OverlayChanged;

    /// <summary>Raised when the user asks to see onboarding again.</summary>
    public event Action? OnboardingRequested;

    public IReadOnlyList<LicenseEntry> Licenses { get; } =
    [
        new("hidapi 0.16.0", "BSD-3-Clause", "talks to controllers over USB and Bluetooth"),
        new("WPF-UI 4.3", "MIT", "Fluent controls and icons"),
        new("Fluent System Icons", "MIT", "icons (bundled with WPF-UI)"),
        new("CommunityToolkit.Mvvm", "MIT", "view models"),
        new("Microsoft.Extensions.Hosting", "MIT", "app start-up"),
        new("Serilog", "Apache-2.0", "logs"),
        new("Cascadia Mono", "SIL OFL 1.1", "hex dumps"),
        new("Sora", "SIL OFL 1.1", "the logo (as outlines only)"),
        new("Trigger effect packing by John \"Nielk1\" Klein", "MIT", "adaptive trigger bytes"),
    ];

    [ObservableProperty] private bool _closeToTray;
    [ObservableProperty] private bool _whiteBody;
    [ObservableProperty] private bool _fixedAccent;
    [ObservableProperty] private bool _reduceMotion;
    [ObservableProperty] private bool _transparency;
    [ObservableProperty] private bool _gyroTilt;
    [ObservableProperty] private bool _maskPersonalData;
    [ObservableProperty] private bool _performanceOverlay;

    partial void OnCloseToTrayChanged(bool value) => Save(s => s with { General = s.General with { CloseToTray = value } });
    partial void OnWhiteBodyChanged(bool value) => SaveAppearance(s => s with { Appearance = s.Appearance with { BodyColor = value ? "white" : "graphite" } });
    partial void OnFixedAccentChanged(bool value) => SaveAppearance(s => s with { Appearance = s.Appearance with { FixedAccent = value } });
    partial void OnReduceMotionChanged(bool value) => SaveAppearance(s => s with { Appearance = s.Appearance with { ReduceMotion = value } });
    partial void OnTransparencyChanged(bool value) => SaveAppearance(s => s with { Appearance = s.Appearance with { Transparency = value } });
    partial void OnGyroTiltChanged(bool value) => SaveAppearance(s => s with { Appearance = s.Appearance with { GyroTilt = value } });

    partial void OnMaskPersonalDataChanged(bool value)
    {
        if (_loading) return;
        AppLog.Masker.Enabled = value;
        Save(s => s with { Privacy = s.Privacy with { MaskPersonalData = value } });
        _host.ReloadSettings();
    }

    partial void OnPerformanceOverlayChanged(bool value)
    {
        if (_loading) return;
        Save(s => s with { Developer = s.Developer with { PerformanceOverlay = value } });
        OverlayChanged?.Invoke(value);
    }

    /// <summary>Keeps the switch in step when the overlay is toggled with Ctrl+Shift+P.</summary>
    public void SyncOverlay(bool on)
    {
        _loading = true;
        PerformanceOverlay = on;
        _loading = false;
    }

    [RelayCommand]
    private void ShowOnboarding() => OnboardingRequested?.Invoke();

    private void SaveAppearance(Func<AppSettings, AppSettings> change)
    {
        if (_loading) return;
        Save(change);
        AppearanceChanged?.Invoke();
    }

    private void Save(Func<AppSettings, AppSettings> change)
    {
        if (_loading) return;
        _settings.Update(change);
    }
}
