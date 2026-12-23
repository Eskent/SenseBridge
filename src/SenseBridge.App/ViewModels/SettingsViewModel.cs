using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SenseBridge.App.Localization;
using SenseBridge.App.Services;
using SenseBridge.Diagnostics;
using SenseBridge.Logging;
using SenseBridge.Settings;

namespace SenseBridge.App.ViewModels;

public sealed record LicenseEntry(string Name, string License, string Use);

/// <summary>A language choice. Native names are never translated; "same as Windows" is.</summary>
public sealed class LanguageOption(string code) : LocalizedObject
{
    public string Code { get; } = code;
    public string Name => Code switch
    {
        "en" => "English",
        "uk" => "Українська",
        _ => Loc.T("Settings.LanguageSystem"),
    };
}

/// <summary>Settings page (SPEC §8.5 item 10). Each switch saves at once; host-side settings are reloaded by the host.</summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly SettingsStore _settings;
    private readonly HostClient _host;
    private readonly Autostart? _autostart;
    private bool _loading;

    public SettingsViewModel(SettingsStore settings, HostClient host, ShellViewModel shell)
    {
        _settings = settings;
        _host = host;
        Shell = shell;
        // Starting with Windows is the real install's: the demo and a test copy (SENSEBRIDGE_HOME) leave it alone.
        if (OperatingSystem.IsWindows() && !AppPaths.IsDemo && !AppPaths.IsIsolated)
            _autostart = new Autostart(new RegistryStartEntries(), System.IO.Path.Combine(AppContext.BaseDirectory, "SenseBridge.Host.exe"));
        _loading = true;
        LoadAutostart();
        var s = settings.Current;
        CloseToTray = s.General.CloseToTray;
        GamepadNavigation = s.General.GamepadNavigation;
        UiHaptics = s.General.UiHaptics;
        WhiteBody = s.Appearance.BodyColor == "white";
        FixedAccent = s.Appearance.FixedAccent;
        ReduceMotion = s.Appearance.ReduceMotion;
        Transparency = s.Appearance.Transparency;
        GyroTilt = s.Appearance.GyroTilt;
        MaskPersonalData = s.Privacy.MaskPersonalData;
        PerformanceOverlay = s.Developer.PerformanceOverlay;
        SelectedLanguage = Languages.FirstOrDefault(l => l.Code == s.Language) ?? Languages[0];
        _loading = false;
        DataFolder = AppLog.Masker.Mask(AppLog.DataDirectory);
        SettingsFolder = AppLog.Masker.Mask(settings.Directory);
        Loc.Changed += () =>
        {
            Licenses = LicenseList();
            var loading = _loading;
            _loading = true;
            LoadAutostart(); // its note is a text in the interface language
            _loading = loading;
        };
    }

    public ShellViewModel Shell { get; }
    public string DataFolder { get; }
    public string SettingsFolder { get; }
    public string Version => Shell.VersionText;

    /// <summary>Raised when an appearance option changed so the window can apply it at once.</summary>
    public event Action? AppearanceChanged;

    /// <summary>Raised when the performance overlay switch changed.</summary>
    public event Action<bool>? OverlayChanged;

    /// <summary>Raised when the user asks to see onboarding again.</summary>
    public event Action? OnboardingRequested;

    /// <summary>Open-source parts and what each does, in the interface language.</summary>
    [ObservableProperty] private IReadOnlyList<LicenseEntry> _licenses = LicenseList();

    private static IReadOnlyList<LicenseEntry> LicenseList() =>
    [
        new("hidapi 0.16.0", "BSD-3-Clause", Loc.T("License.Hidapi")),
        new("WPF-UI 4.3", "MIT", Loc.T("License.WpfUi")),
        new("Fluent System Icons", "MIT", Loc.T("License.Icons")),
        new("CommunityToolkit.Mvvm", "MIT", Loc.T("License.Mvvm")),
        new("Microsoft.Extensions.Hosting", "MIT", Loc.T("License.Hosting")),
        new("Serilog", "Apache-2.0", Loc.T("License.Serilog")),
        new("Cascadia Mono", "SIL OFL 1.1", Loc.T("License.Cascadia")),
        new("Sora", "SIL OFL 1.1", Loc.T("License.Sora")),
        new("TriggerEffectGenerator · Nielk1", "MIT", Loc.T("License.Nielk1")),
        new("DSZ", "MIT", Loc.T("License.Dsz")),
        new(".NET", "MIT", Loc.T("License.Dotnet")),
    ];

    /// <summary>Interface languages: same as Windows, English, Ukrainian (SPEC §8.9).</summary>
    public IReadOnlyList<LanguageOption> Languages { get; } = [.. Loc.Codes.Select(c => new LanguageOption(c))];

    [ObservableProperty] private LanguageOption? _selectedLanguage;

    partial void OnSelectedLanguageChanged(LanguageOption? value)
    {
        if (_loading || value is null) return;
        Loc.Instance.SetLanguage(value.Code);
        Save(s => s with { Language = value.Code });
        _host.ReloadSettings(); // the tray menu follows
    }

    [ObservableProperty] private bool _closeToTray;
    [ObservableProperty] private bool _gamepadNavigation;
    [ObservableProperty] private bool _uiHaptics;
    [ObservableProperty] private bool _whiteBody;
    [ObservableProperty] private bool _fixedAccent;
    [ObservableProperty] private bool _reduceMotion;
    [ObservableProperty] private bool _transparency;
    [ObservableProperty] private bool _gyroTilt;
    [ObservableProperty] private bool _maskPersonalData;
    [ObservableProperty] private bool _performanceOverlay;

    partial void OnCloseToTrayChanged(bool value) => Save(s => s with { General = s.General with { CloseToTray = value } });

    // ── Starting with Windows ──

    [ObservableProperty] private bool _autostartOn;

    /// <summary>The switch can be used: the real install, and not switched off in Task Manager.</summary>
    [ObservableProperty] private bool _autostartAvailable;

    /// <summary>Why the switch is off and cannot be used here, or null.</summary>
    [ObservableProperty] private string? _autostartNote;

    private void LoadAutostart()
    {
        var state = _autostart?.State ?? AutostartState.Off;
        AutostartOn = state == AutostartState.On;
        AutostartAvailable = _autostart is not null && state != AutostartState.DisabledInTaskManager;
        AutostartNote = _autostart is null ? Loc.T("Settings.AutostartUnavailable")
            : state == AutostartState.DisabledInTaskManager ? Loc.T("Settings.AutostartDisabled")
            : null;
    }

    partial void OnAutostartOnChanged(bool value)
    {
        if (_loading || _autostart is null) return;
        try
        {
            _autostart.Set(value);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.IO.IOException or System.Security.SecurityException)
        {
            Serilog.Log.Warning(ex, "Starting with Windows could not be changed");
        }
        _loading = true;
        LoadAutostart();
        _loading = false;
    }

    partial void OnGamepadNavigationChanged(bool value)
    {
        if (_loading) return;
        Save(s => s with { General = s.General with { GamepadNavigation = value } });
        _host.ReloadSettings(); // the host pauses profile keys while the window has the controller
    }

    partial void OnUiHapticsChanged(bool value) => Save(s => s with { General = s.General with { UiHaptics = value } });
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

    /// <summary>Exits SenseBridge completely: the background part undoes its changes and the window closes with it.</summary>
    [RelayCommand]
    private void ExitApp() => _host.QuitHost();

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
