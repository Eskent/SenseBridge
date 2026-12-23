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
    private readonly ProfileLibrary _profiles;
    private readonly Autostart? _autostart;
    private bool _loading;

    public SettingsViewModel(SettingsStore settings, HostClient host, ShellViewModel shell, ProfileLibrary profiles)
    {
        _settings = settings;
        _host = host;
        _profiles = profiles;
        Shell = shell;
        // Starting with Windows is the real install's: the demo and a test copy (SENSEBRIDGE_HOME) leave it alone.
        if (OperatingSystem.IsWindows() && !AppPaths.IsDemo && !AppPaths.IsIsolated)
            _autostart = new Autostart(new RegistryStartEntries(), System.IO.Path.Combine(AppContext.BaseDirectory, "SenseBridge.Host.exe"));
        LoadFields();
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

    /// <summary>Every switch from the settings, without saving anything back.</summary>
    private void LoadFields()
    {
        _loading = true;
        LoadAutostart();
        var s = _settings.Current;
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
        CheckForUpdates = s.Updates.CheckForUpdates;
        NotifyBattery = s.Notifications.LowBattery;
        NotifyEmulation = s.Notifications.EmulationFailed;
        NotifyPrograms = s.Notifications.OtherPrograms;
        SelectedLanguage = Languages.FirstOrDefault(l => l.Code == s.Language) ?? Languages[0];
        _loading = false;
    }

    // ── Notifications (the host shows them from the tray icon) ──

    [ObservableProperty] private bool _notifyBattery;
    [ObservableProperty] private bool _notifyEmulation;
    [ObservableProperty] private bool _notifyPrograms;

    partial void OnNotifyBatteryChanged(bool value) => SaveNotifications(n => n with { LowBattery = value });

    partial void OnNotifyEmulationChanged(bool value) => SaveNotifications(n => n with { EmulationFailed = value });

    partial void OnNotifyProgramsChanged(bool value) => SaveNotifications(n => n with { OtherPrograms = value });

    private void SaveNotifications(Func<NotificationSettings, NotificationSettings> change)
    {
        if (_loading) return;
        Save(s => s with { Notifications = change(s.Notifications) });
        _host.ReloadSettings();
    }

    // ── Updates (off by default: no network requests at all) ──

    [ObservableProperty] private bool _checkForUpdates;

    /// <summary>"SenseBridge 0.1.1 is out." while a newer release is known, or null.</summary>
    [ObservableProperty] private string? _updateText;
    private string? _updatePage;

    partial void OnCheckForUpdatesChanged(bool value)
    {
        if (_loading) return;
        Save(s => s with { Updates = s.Updates with { CheckForUpdates = value } });
        if (value) _ = CheckForUpdateAsync(force: true);
        else UpdateText = null;
    }

    /// <summary>Asks GitHub when the user turned it on and the last answer is a day old; a newer release shows a toast.</summary>
    public async Task CheckForUpdateAsync(bool force = false)
    {
        var u = _settings.Current.Updates;
        if (!u.CheckForUpdates || AppPaths.IsDemo) return;
        if (!force && u.LastChecked is { } last && DateTimeOffset.Now - last < UpdateCheck.Interval) return;
        var release = await UpdateCheck.NewerThanAsync(AppInfo.Version).ConfigureAwait(true);
        Save(s => s with { Updates = s.Updates with { LastChecked = DateTimeOffset.Now } });
        if (release is null) return;
        _updatePage = release.Page;
        UpdateText = Loc.F("Update.Available", release.Version);
        Shell.ShowToast(UpdateText, null, Loc.T("Update.Open"), OpenReleasePage);
    }

    [RelayCommand]
    private void OpenReleasePage()
    {
        if (_updatePage is null || !_updatePage.StartsWith(UpdateCheck.ReleasesPage, StringComparison.Ordinal)) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_updatePage) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Serilog.Log.Warning(ex, "The browser could not be opened");
        }
    }

    public ShellViewModel Shell { get; }

    /// <summary>Opens a file of one type (set by the page); null when cancelled.</summary>
    public Func<string, string?>? AskOpenPath { get; set; }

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

    // ── Backup and reset ──

    [RelayCommand]
    private void SaveBackup()
    {
        if (Shell.AskSavePath?.Invoke(SettingsBackup.DefaultFileName()) is not { } path) return;
        try
        {
            SettingsBackup.Create(path, _settings.Current, _profiles.Store.LoadAll());
            Shell.ShowToast(Loc.T("Settings.BackupSaved"), path);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            Serilog.Log.Warning(ex, "Backup could not be saved");
            Shell.ShowToast(Loc.T("Settings.BackupFailed"), null);
        }
    }

    [RelayCommand]
    private void RestoreBackup()
    {
        if (AskOpenPath?.Invoke(Loc.T("Settings.BackupFilter")) is not { } path) return;
        try
        {
            var backup = SettingsBackup.Read(path);
            var safety = System.IO.Path.Combine(_settings.Directory, "backups", "before-restore-" + SettingsBackup.DefaultFileName()["SenseBridge-backup-".Length..]);
            var waiting = SettingsBackup.Restore(backup, _settings, _profiles.Store, safety);
            Apply();
            _profiles.Reload();
            _host.ReloadProfiles();
            Shell.ShowToast(waiting == 0 ? Loc.T("Settings.BackupRestored") : Loc.F("Settings.BackupRestoredWaiting", waiting), safety);
        }
        catch (Exception ex) when (ex is System.IO.InvalidDataException or System.IO.IOException or UnauthorizedAccessException)
        {
            Serilog.Log.Warning(ex, "Backup could not be restored");
            Shell.ShowToast(Loc.T("Settings.BackupUnreadable"), null);
        }
    }

    /// <summary>One section back to how SenseBridge starts, with Undo: general, window, appearance, privacy or all.</summary>
    [RelayCommand]
    private void Reset(string section)
    {
        var before = _settings.Current;
        var fresh = new AppSettings();
        // What SenseBridge has learnt about this PC and user stays: the tour was seen, the window's place, notes shown once.
        var general = fresh.General with
        {
            OnboardingDone = before.General.OnboardingDone,
            TrayHintShown = before.General.TrayHintShown,
            AdminNoticeShown = before.General.AdminNoticeShown,
        };
        var after = section switch
        {
            "general" => before with { General = before.General with { CloseToTray = general.CloseToTray } },
            "window" => before with { General = before.General with { GamepadNavigation = general.GamepadNavigation, UiHaptics = general.UiHaptics } },
            "appearance" => before with { Appearance = fresh.Appearance },
            "privacy" => before with { Privacy = fresh.Privacy },
            _ => fresh with { General = general, Window = before.Window, Lighting = before.Lighting },
        };
        _settings.Save(after);
        Apply();
        Shell.ShowToast(Loc.T(section == "all" ? "Settings.ResetAllDone" : "Settings.ResetDone"), null, Loc.T("Settings.Undo"), () =>
        {
            _settings.Save(before);
            Apply();
        });
    }

    /// <summary>The settings changed as a whole (reset, undo, restore): the page, the window and the host follow.</summary>
    private void Apply()
    {
        LoadFields();
        var s = _settings.Current;
        Loc.Instance.SetLanguage(s.Language);
        AppLog.Masker.Enabled = s.Privacy.MaskPersonalData;
        AppearanceChanged?.Invoke();
        OverlayChanged?.Invoke(s.Developer.PerformanceOverlay);
        _host.ReloadSettings();
    }

    private void Save(Func<AppSettings, AppSettings> change)
    {
        if (_loading) return;
        _settings.Update(change);
    }
}
