using System.Collections.ObjectModel;
using System.Text;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SenseBridge.App.Localization;
using SenseBridge.App.Services;
using SenseBridge.Devices;
using SenseBridge.Diagnostics;
using SenseBridge.Ipc;
using SenseBridge.Logging;
using SenseBridge.Protocol;
using SenseBridge.Settings;
using SenseBridge.Virtual;
using Wpf.Ui.Controls;

namespace SenseBridge.App.ViewModels;

/// <summary>A navigation entry. Pages from later phases are listed with an honest "coming in phase N" page.</summary>
public sealed partial class NavItem(string key, SymbolRegular icon, int? phase = null) : LocalizedObject
{
    public string Key { get; } = key;
    public string Title => Loc.T($"Nav.{Key}");
    public SymbolRegular Icon { get; } = icon;

    /// <summary>Phase that brings this page (SPEC §13), or null when it is available now.</summary>
    public int? Phase { get; } = phase;

    /// <summary>What the page will do, shown on its placeholder.</summary>
    public string? Blurb => Phase is null ? null : Loc.T($"Nav.{Key}.Blurb");

    public string? Badge => Phase is null ? null : Loc.T("Nav.Soon");

    public string? PhaseText => Phase is { } p ? Loc.F("Nav.ComingInPhase", p) : null;

    [ObservableProperty] private bool _isSelected;
}

/// <summary>A profile in the header's switcher.</summary>
public sealed class ProfileMenuItem(string id, string name, bool isChosen, bool isRunning)
{
    public string Id { get; } = id;
    public string Name { get; } = name;

    /// <summary>The user's choice (checked).</summary>
    public bool IsChosen { get; } = isChosen;

    /// <summary>Running now, but because a game is in front.</summary>
    public bool IsRunningForGame { get; } = isRunning && !isChosen;

    /// <summary>Running now, chosen or for a game.</summary>
    public bool IsRunning { get; } = isRunning;
}

/// <summary>One connected controller in the header switcher and on Home.</summary>
public sealed partial class DeviceItemViewModel(IControllerView session) : ObservableObject
{
    public IControllerView Session { get; } = session;
    public string Title => ShellViewModel.KindName(Session.Kind);
    public string TransportText => Loc.T(Session.Transport == Transport.Usb ? "Transport.Usb" : "Transport.Bluetooth") +
                                   (Session.IsSimulated ? Loc.T("Transport.Demo") : "");
    public SymbolRegular TransportIcon => Session.Transport == Transport.Usb ? SymbolRegular.UsbStick24 : SymbolRegular.Bluetooth24;

    [ObservableProperty] private int _battery;
    [ObservableProperty] private bool _isCharging;
    [ObservableProperty] private string _batteryText = "";
    [ObservableProperty] private EmulationMode _emulation;
    [ObservableProperty] private bool _hidden;

    /// <summary>Home's "Games see" line.</summary>
    public string GamesSeeText => Emulation == EmulationMode.Off
        ? Loc.T("Home.ThisControllerAsItIs")
        : Loc.F("Emulation.GamesSee", Loc.T($"Emulation.Device.{Emulation}"));

    partial void OnEmulationChanged(EmulationMode value) => OnPropertyChanged(nameof(GamesSeeText));

    /// <summary>Refreshes battery fields (about twice a second) and texts after a language change.</summary>
    public void Refresh()
    {
        var st = Session.GetState();
        Battery = st.BatteryPercent;
        IsCharging = st.Charging is ChargingState.Charging;
        BatteryText = Loc.T(st.Charging switch
        {
            ChargingState.Charging => "Battery.Charging",
            ChargingState.Full => "Battery.Full",
            _ => "Battery.OnBattery",
        });
        OnPropertyChanged(nameof(TransportText));
        OnPropertyChanged(nameof(GamesSeeText));
    }
}

/// <summary>
/// The window frame: controllers, selection, navigation, notices and system checks shared by all pages.
/// Host events arrive on the pipe reader thread and are marshalled to the UI thread here.
/// </summary>
public sealed partial class ShellViewModel : ObservableObject, IDisposable
{
    private readonly HostClient _host;
    private readonly ProfileLibrary _profiles;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private readonly DispatcherTimer _slowTimer = new(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(500) };
    private int _slowTicks;

    /// <summary>Set by the window: background checks pause while it is minimised.</summary>
    public bool IsWindowMinimized { get; set; }

    public ShellViewModel(HostClient host, ProfileLibrary profiles, SettingsStore settings, StartupInfo startup)
    {
        _host = host;
        _profiles = profiles;
        Settings = settings;
        Startup = startup;
        _dispatcher = Dispatcher.CurrentDispatcher;

        NavItems =
        [
            new("home", SymbolRegular.Home24),
            new("lighting", SymbolRegular.Lightbulb24),
            new("triggers", SymbolRegular.Gauge24),
            new("haptics", SymbolRegular.PhoneVibrate24),
            new("mapping", SymbolRegular.XboxController24),
            new("profiles", SymbolRegular.Layer24),
            new("virtual", SymbolRegular.PlugConnected24),
            new("lab", SymbolRegular.Beaker24),
        ];
        SettingsItem = new NavItem("settings", SymbolRegular.Settings24);
        Loc.Changed += OnLanguageChanged;

        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            IsToastOpen = false;
        };
        _slowTimer.Tick += (_, _) => SlowTick();
        _slowTimer.Start();

        _host.DeviceAdded += d => _dispatcher.BeginInvoke(() => OnConnected(d));
        _host.DeviceRemoved += (d, _) => _dispatcher.BeginInvoke(() => OnDisconnected(d));
        _host.Notice += (kind, title, text, path) => _dispatcher.BeginInvoke(() => OnNotice(kind, title, text, path));
        _host.Bluetooth += b => _dispatcher.BeginInvoke(() => ShowBluetooth(b));
        _host.EmulationChanged += (d, error) => _dispatcher.BeginInvoke(() => OnEmulation(d, error));
        profiles.Changed += UpdateProfile;

        foreach (var d in _host.Devices) OnConnected(d);
        IsDemo = _host.IsDemo;
        VersionText = $"v{AppInfo.Version}";

        IsCrashBannerOpen = startup.PreviousRunCrashed && startup.Capture is null; // pictures show the usual state
        UpdateTexts();
        UpdateProfile();
        Navigate("home");
        CheckConflicts();
        CheckFiles();
        _host.Listening();
    }

    private BluetoothSummary? _bluetooth;

    private void OnLanguageChanged()
    {
        UpdateTexts();
        UpdateProfile();
        foreach (var d in Devices) d.Refresh();
        if (_bluetooth is not null) ShowBluetooth(_bluetooth);
        CheckConflicts();
    }

    private void UpdateTexts()
    {
        CrashBannerText = Startup.RolledBack > 0 ? Loc.F("Crash.TextRolledBack", Startup.RolledBack) : Loc.T("Crash.Text");
        if (_bluetooth is null) BluetoothTitle = Loc.T("Bt.Checking");
    }

    public SettingsStore Settings { get; }
    public StartupInfo Startup { get; }
    public HostClient Host => _host;
    public IReadOnlyList<NavItem> NavItems { get; }
    public NavItem SettingsItem { get; }
    public ObservableCollection<DeviceItemViewModel> Devices { get; } = [];
    public IControllerView? Session => SelectedDevice?.Session;

    /// <summary>Raised after the selected controller changed (also to/from none).</summary>
    public event Action? SessionChanged;

    /// <summary>Raised when a page should be shown; the window animates the change.</summary>
    public event Action<NavItem>? Navigated;

    /// <summary>Asks the view for a zip path (null = cancelled).</summary>
    public Func<string, string?>? AskSavePath { get; set; }

    /// <summary>Opens a folder or file in Explorer.</summary>
    public Action<string>? Reveal { get; set; }

    /// <summary>Text the performance overlay adds to the diagnostics zip.</summary>
    public Func<string?>? PerfSnapshot { get; set; }

    [ObservableProperty] private NavItem? _currentPage;
    [ObservableProperty] private DeviceItemViewModel? _selectedDevice;
    [ObservableProperty] private bool _hasDevice;
    [ObservableProperty] private bool _noDevices = true;
    [ObservableProperty] private bool _hasSeveralDevices;
    [ObservableProperty] private bool _isDemo;
    [ObservableProperty] private string _versionText = "";
    [ObservableProperty] private bool _isNavCollapsed;

    [ObservableProperty] private bool _isToastOpen;
    [ObservableProperty] private string _toastText = "";
    [ObservableProperty] private string? _toastPath;

    /// <summary>The toast's action button (Undo), or null for none.</summary>
    [ObservableProperty] private string? _toastActionText;
    private Action? _toastAction;
    [ObservableProperty] private bool _isErrorOpen;
    [ObservableProperty] private string _errorTitle = "";
    [ObservableProperty] private string _errorMessage = "";
    [ObservableProperty] private bool _errorCanRetry;
    private Action? _errorRetry;
    [ObservableProperty] private bool _isCrashBannerOpen;
    [ObservableProperty] private string _crashBannerText = "";

    [ObservableProperty] private bool _bluetoothKnown;
    [ObservableProperty] private bool _bluetoothProblem;
    [ObservableProperty] private string _bluetoothTitle = "";
    [ObservableProperty] private string _bluetoothText = "";
    [ObservableProperty] private bool _hasConflicts;
    [ObservableProperty] private string _conflictTitle = "";
    [ObservableProperty] private string _conflictText = "";
    [ObservableProperty] private bool _steamRunning;

    public static string KindName(ControllerKind k) => k switch
    {
        ControllerKind.DualSense => "DualSense",
        ControllerKind.DualSenseEdge => "DualSense Edge",
        _ => "DualShock 4",
    };

    // ── Navigation ─────────────────────────────────────────────────────────

    private readonly Stack<string> _history = new();
    private bool _goingBack;

    [RelayCommand]
    public void Navigate(string key)
    {
        var item = key == SettingsItem.Key ? SettingsItem : NavItems.FirstOrDefault(n => n.Key == key);
        if (item is null || item == CurrentPage) return;
        if (CurrentPage is { } previous && !_goingBack)
        {
            _history.Push(previous.Key);
            if (_history.Count > 32) _history.TrimExcess();
        }
        foreach (var n in NavItems) n.IsSelected = n == item;
        SettingsItem.IsSelected = item == SettingsItem;
        CurrentPage = item;
        Navigated?.Invoke(item);
    }

    /// <summary>Back to the page before (the controller's ○). False when there is none.</summary>
    public bool GoBack()
    {
        while (_history.Count > 0)
        {
            var key = _history.Pop();
            if (key == CurrentPage?.Key) continue;
            _goingBack = true;
            Navigate(key);
            _goingBack = false;
            return true;
        }
        return false;
    }

    /// <summary>The previous or next page in the list (the controller's L1 and R1).</summary>
    public bool NavigateBy(int step)
    {
        IReadOnlyList<NavItem> pages = [.. NavItems, SettingsItem];
        var i = CurrentPage is null ? -1 : pages.ToList().IndexOf(CurrentPage);
        var next = Math.Clamp(i + step, 0, pages.Count - 1);
        if (next == i) return false;
        Navigate(pages[next].Key);
        return true;
    }

    [RelayCommand]
    private void ToggleNav() => IsNavCollapsed = !IsNavCollapsed;

    // ── Profiles ───────────────────────────────────────────────────────────

    public ProfileLibrary Profiles => _profiles;

    /// <summary>The running profile's name.</summary>
    [ObservableProperty] private string _profileName = "";

    /// <summary>"Running for game.exe" while a game's profile runs, else null.</summary>
    [ObservableProperty] private string? _profileGameText;

    /// <summary>Home's profile line: the name, and the game that switched to it.</summary>
    [ObservableProperty] private string _profileText = "";

    [ObservableProperty] private IReadOnlyList<ProfileMenuItem> _profileMenu = [];

    private void UpdateProfile()
    {
        var active = _profiles.Active;
        ProfileName = active.Name;
        ProfileGameText = _profiles.Game is { } game && active.Id != _profiles.BaseId ? Loc.F("Profiles.RunningFor", game) : null;
        ProfileText = ProfileGameText is null ? active.Name : $"{active.Name} · {ProfileGameText}";
        ProfileMenu = [.. _profiles.All.Select(p => new ProfileMenuItem(p.Id, p.Name, p.Id == _profiles.BaseId, p.Id == active.Id))];
    }

    [RelayCommand]
    private void ChooseProfile(ProfileMenuItem item) => _profiles.Choose(item.Id);

    [RelayCommand]
    private void SelectDevice(DeviceItemViewModel device) => SelectedDevice = device;

    // ── Devices ────────────────────────────────────────────────────────────

    private void OnConnected(RemoteController s)
    {
        if (Devices.Any(d => d.Session.Id == s.Id)) return;
        var item = new DeviceItemViewModel(s);
        item.Refresh();
        Devices.Add(item);
        SelectedDevice ??= item;
        UpdateDeviceFlags();
    }

    private void OnDisconnected(IControllerView s)
    {
        var item = Devices.FirstOrDefault(d => d.Session == s);
        if (item is null) return;
        if (SelectedDevice == item) SelectedDevice = null;
        Devices.Remove(item);
        SelectedDevice ??= Devices.FirstOrDefault();
        UpdateDeviceFlags();
    }

    private void UpdateDeviceFlags()
    {
        HasDevice = SelectedDevice is not null;
        NoDevices = Devices.Count == 0;
        HasSeveralDevices = Devices.Count > 1;
    }

    partial void OnSelectedDeviceChanged(DeviceItemViewModel? value)
    {
        UpdateDeviceFlags();
        SessionChanged?.Invoke();
    }

    private void SlowTick()
    {
        foreach (var d in Devices) d.Refresh();
        // Every 5 s while the window is visible; a minimised window does not look.
        if (++_slowTicks % 10 == 0 && !IsWindowMinimized) CheckConflicts();
    }

    private int _checkingConflicts;

    /// <summary>Looks at the running programs in the background (a process snapshot takes milliseconds) and shows the result.</summary>
    private void CheckConflicts()
    {
        if (Interlocked.Exchange(ref _checkingConflicts, 1) != 0) return;
        Task.Run(() =>
        {
            try
            {
                var (found, steam) = ConflictCheck.Scan();
                _dispatcher.BeginInvoke(() => ShowConflicts(found, steam));
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "Checking for other controller programs failed");
            }
            finally
            {
                Volatile.Write(ref _checkingConflicts, 0);
            }
        });
    }

    private void ShowConflicts(IReadOnlyList<ConflictingProgram> found, bool steam)
    {
        HasConflicts = found.Count > 0;
        if (found.Count > 0)
        {
            ConflictTitle = found.Count == 1
                ? Loc.F("Conflict.OneRunning", found[0].Name)
                : Loc.F("Conflict.ManyRunning", string.Join(", ", found.Select(f => f.Name)));
            ConflictText = Loc.T(found[0].Kind switch
            {
                ConflictKind.Lights => "Conflict.AdviceTriggers",
                ConflictKind.Firmware => "Conflict.AdviceFirmware",
                _ => "Conflict.AdviceTwoControllers",
            });
        }
        SteamRunning = steam;
    }

    // ── Emulation ──────────────────────────────────────────────────────────

    /// <summary>A controller's emulation changed (on the UI thread); the string is an error code or null.</summary>
    public event Action<RemoteController, string?>? EmulationChanged;

    private void OnEmulation(RemoteController device, string? error)
    {
        if (Devices.FirstOrDefault(d => d.Session == device) is { } item)
        {
            item.Emulation = device.Emulation;
            item.Hidden = device.Hidden;
        }
        EmulationChanged?.Invoke(device, error);
        if (error is null) return;
        // HidHide held by its settings app, or a start that failed: trying again is the button.
        Action? retry = error == "hidhide-busy" || error.StartsWith("failed:", StringComparison.Ordinal)
            ? () => _host.ReloadProfiles(retryEmulation: true)
            : null;
        ShowError(Loc.T(error == "hidhide-missing" ? "Emulation.HidHideMissingTitle" : "Emulation.ErrorTitle"), EmulationError(error), retry);
    }

    /// <summary>The host's error codes in the interface language (see the host's EmulationService).</summary>
    public static string EmulationError(string code) => code switch
    {
        "demo" => Loc.T("Emulation.ErrorDemo"),
        "usbip-missing" => Loc.T("Emulation.ErrorUsbipMissing"),
        "usbip-unsafe" => Loc.T("Emulation.ErrorUsbipUnsafe"),
        "usbip-unknown" => Loc.T("Emulation.ErrorUsbipUnknown"),
        "detached" => Loc.T("Emulation.ErrorDetached"),
        "hidhide-busy" => Loc.T("Emulation.ErrorHidHideBusy"),
        "hidhide-missing" => Loc.T("Emulation.HidHideMissing"),
        // What to do, by why it failed; an older host's raw message falls back to the general advice.
        "failed:" + FailureCode.Timeout => Loc.T("Emulation.Error.Timeout"),
        "failed:" + FailureCode.Refused => Loc.T("Emulation.Error.Refused"),
        "failed:" + FailureCode.Port => Loc.T("Emulation.Error.Port"),
        "failed:" + FailureCode.Denied => Loc.T("Emulation.Error.Denied"),
        _ => Loc.T("Emulation.ErrorFailed"),
    };

    // ── Notices ────────────────────────────────────────────────────────────

    private void OnNotice(NoticeKind kind, string? title, string? text, string? path)
    {
        switch (kind, title)
        {
            case (_, "resolved"):
                ClearAttention(text);
                break;
            case (_, "journal-recovered"):
                {
                    var changes = (text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
                        .Select(k => Loc.T(k == "mic-mute" ? "Attention.Change.Microphone" : "Attention.Change.HidHide"));
                    SetAttention(new AttentionItem("journal-recovered", Loc.T("Attention.JournalRecovered.Title"),
                        Loc.F("Attention.JournalRecovered.Text", string.Join(", ", changes.Distinct())),
                        Loc.T("Attention.JournalRecovered.Undo"), Loc.T("Attention.LeaveAsIs"),
                        yes => _host.AnswerNotice("journal-recovered", yes)));
                    break;
                }
            case (_, "hidhide-foreign"):
                SetAttention(new AttentionItem("hidhide-foreign", Loc.T("Attention.HiddenByOthers.Title"),
                    Loc.F("Attention.HiddenByOthers.Text", text), Loc.T("Attention.HiddenByOthers.Show"), Loc.T("Attention.LeaveAsIs"),
                    yes => _host.AnswerNotice("hidhide-foreign", yes)));
                break;
            case (_, "hidhide-busy"):
                SetAttention(new AttentionItem("hidhide-busy", Loc.T("Attention.HidHideBusy.Title"), Loc.T("Attention.HidHideBusy.Text"), null, null, null));
                break;
            case (NoticeKind.Saved, "session"):
                ShowToast(Loc.F("Notice.SessionSaved", text), path);
                break;
            case (NoticeKind.Saved, "diagnostics"):
                ShowToast(Loc.T("Notice.DiagnosticsSaved"), path);
                IsCrashBannerOpen = false;
                if (_reportAfterSave)
                {
                    // The zip is ready: show it, and open the form it goes into.
                    _reportAfterSave = false;
                    if (path is not null) Reveal?.Invoke(path);
                    OpenProblemForm();
                }
                break;
            case (NoticeKind.Error, "diagnostics"):
                _reportAfterSave = false;
                ShowError(Loc.T("Notice.DiagnosticsFailed"), Loc.T("Notice.DiagnosticsFailedText"));
                break;
            case (NoticeKind.Info, "panic-restore"):
                ShowToast(Loc.T("Notice.PanicRestored"), null);
                break;
            case (NoticeKind.Error, "haptics-file"):
                ShowError(Loc.T("Haptics.File.Failed"), Loc.T(text switch
                {
                    "format" => "Haptics.File.Format",
                    "long" => "Haptics.File.Long",
                    _ => "Haptics.File.Unreadable",
                }));
                break;
            case (NoticeKind.Error, "open-failed"):
                // The host sends the device name in the path field for this notice.
                ShowError(Loc.F("Notice.OpenFailed", path), Loc.F("Notice.CloseOtherApps", text));
                break;
            case (NoticeKind.Error, _):
                ShowError(title ?? Loc.T("Notice.Error"), Loc.F("Notice.CloseOtherApps", text));
                break;
            default:
                ShowToast(title ?? "", path);
                break;
        }
    }

    public void ShowToast(string text, string? path, string? actionText = null, Action? action = null)
    {
        ToastText = text;
        ToastPath = path;
        _toastAction = action;
        ToastActionText = action is null ? null : actionText;
        IsToastOpen = true;
        _toastTimer.Stop();
        // An offer to undo stays long enough to be read and taken.
        _toastTimer.Interval = TimeSpan.FromSeconds(action is null ? 4 : 10);
        _toastTimer.Start();
    }

    [RelayCommand]
    private void ToastAction()
    {
        var action = _toastAction;
        _toastAction = null;
        IsToastOpen = false;
        action?.Invoke();
    }

    private void ShowError(string title, string message, Action? retry = null)
    {
        ErrorTitle = title;
        ErrorMessage = message;
        _errorRetry = retry;
        ErrorCanRetry = retry is not null;
        IsErrorOpen = true;
    }

    [RelayCommand]
    private void DismissError() => IsErrorOpen = false;

    [RelayCommand]
    private void RetryError()
    {
        IsErrorOpen = false;
        _errorRetry?.Invoke();
    }

    // ── Messages that wait for the user ────────────────────────────────────

    /// <summary>Messages that stay until resolved: from the host (journal, HidHide) and the window's own (files).</summary>
    public System.Collections.ObjectModel.ObservableCollection<AttentionItem> Attention { get; } = [];

    private void SetAttention(AttentionItem item)
    {
        ClearAttention(item.Code);
        Attention.Add(item);
    }

    private void ClearAttention(string? code)
    {
        foreach (var old in Attention.Where(a => a.Code == code).ToList()) Attention.Remove(old);
    }

    /// <summary>
    /// The host died (a crash, "End task"): say so and start a new one. The guard, or the new host before anything else,
    /// undoes the old host's changes; the window stays open meanwhile.
    /// </summary>
    public void OnHostLost()
    {
        foreach (var code in (string[])["journal-recovered", "hidhide-foreign", "hidhide-busy"]) ClearAttention(code);
        SetAttention(new AttentionItem("host-lost", Loc.T("Attention.HostLost.Title"), Loc.T("Attention.HostLost.Text"), null, null, null));
        Task.Run(() =>
        {
            try
            {
                _host.Reconnect();
                _dispatcher.BeginInvoke(() =>
                {
                    ClearAttention("host-lost");
                    ShowToast(Loc.T("Notice.HostBack"), null);
                });
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "SenseBridge.Host could not be started again");
                _dispatcher.BeginInvoke(() => SetAttention(new AttentionItem("host-lost", Loc.T("Attention.HostFailed.Title"),
                    Loc.F("Attention.HostFailed.Text", ex.Message), Loc.T("Shell.TryAgain"), null, _ => OnHostLost())));
            }
        });
    }

    /// <summary>Settings or profile files this start could not use as they are: say what happened and where they are.</summary>
    private void CheckFiles()
    {
        switch (Settings.Problem)
        {
            case SettingsProblem.Corrupt when Settings.CorruptCopy is { } copy:
                SetAttention(new AttentionItem("settings", Loc.T("Attention.SettingsDamaged.Title"),
                    Loc.F(Settings.RestoredBackup > 0 ? "Attention.SettingsDamaged.Restored" : "Attention.SettingsDamaged.Defaults",
                        System.IO.Path.GetFileName(copy)),
                    Loc.T("Shell.ShowInFolder"), Loc.T("Shell.Dismiss"), yes =>
                    {
                        if (yes) Reveal?.Invoke(copy);
                        ClearAttention("settings");
                    }));
                break;
            case SettingsProblem.Busy or SettingsProblem.Newer:
                SetAttention(new AttentionItem("settings",
                    Loc.T(Settings.Problem == SettingsProblem.Busy ? "Attention.SettingsBusy.Title" : "Attention.SettingsNewer.Title"),
                    Loc.T(Settings.Problem == SettingsProblem.Busy ? "Attention.SettingsBusy.Text" : "Attention.SettingsNewer.Text"),
                    null, Loc.T("Shell.Dismiss"), _ => ClearAttention("settings")));
                break;
        }
        if (Elevation.Current == ElevationKind.AlwaysAdmin && !Settings.Current.General.AdminNoticeShown)
        {
            // No boundary to keep on such accounts: work, and say once what that means.
            SetAttention(new AttentionItem("admin", Loc.T("Attention.AlwaysAdmin.Title"), Loc.T("Attention.AlwaysAdmin.Text"),
                null, Loc.T("Shell.Dismiss"), _ => ClearAttention("admin")));
            Settings.Update(s => s with { General = s.General with { AdminNoticeShown = true } });
        }
        if (_profiles.Store.Unreadable is { Count: > 0 } broken)
        {
            SetAttention(new AttentionItem("profiles", Loc.T("Attention.ProfilesUnreadable.Title"),
                Loc.F("Attention.ProfilesUnreadable.Text", string.Join(", ", broken.Select(id => id + ".json"))),
                Loc.T("Shell.ShowInFolder"), Loc.T("Shell.Dismiss"), yes =>
                {
                    if (yes) Reveal?.Invoke(_profiles.Store.PathOf(broken[0]));
                    ClearAttention("profiles");
                }));
        }
    }

    [RelayCommand]
    private void DismissCrashBanner() => IsCrashBannerOpen = false;

    private bool _reportAfterSave;

    /// <summary>Saves a diagnostics zip, then opens the bug form with the version and Windows filled in.</summary>
    [RelayCommand]
    private void ReportProblem()
    {
        var path = AskSavePath?.Invoke(DiagnosticsBundle.DefaultFileName());
        if (path is null) return;
        _reportAfterSave = true;
        _host.SaveDiagnostics(path, PerfSnapshot?.Invoke());
    }

    private static void OpenProblemForm()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                ProblemReport.Url(AppInfo.Version, ProblemReport.WindowsVersion()))
            { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Serilog.Log.Warning(ex, "The browser could not be opened");
        }
    }

    [RelayCommand]
    private void OpenToastPath()
    {
        if (ToastPath is not null) Reveal?.Invoke(ToastPath);
    }

    [RelayCommand]
    private void SaveDiagnostics()
    {
        var path = AskSavePath?.Invoke(DiagnosticsBundle.DefaultFileName());
        if (path is null) return;
        _host.SaveDiagnostics(path, PerfSnapshot?.Invoke());
    }

    [RelayCommand]
    private void OpenLogs() => Reveal?.Invoke(AppLog.DataDirectory);

    [RelayCommand]
    private void RefreshBluetooth()
    {
        _bluetooth = null;
        BluetoothTitle = Loc.T("Bt.Checking");
        _host.RefreshBluetooth();
    }

    [RelayCommand]
    private void PanicRestore() => _host.PanicRestore();

    private void ShowBluetooth(BluetoothSummary r)
    {
        _bluetooth = r;
        BluetoothKnown = true;
        BluetoothProblem = r.Verdict != BluetoothVerdict.Ok;
        BluetoothTitle = r.Verdict switch
        {
            BluetoothVerdict.Ok => Loc.F("Bt.ReadyTitle", r.Radios[0].Version),
            BluetoothVerdict.Old => Loc.T("Bt.OldTitle"),
            _ => Loc.T("Bt.NoneTitle"),
        };
        var sb = new StringBuilder();
        sb.Append(r.Verdict switch
        {
            BluetoothVerdict.Ok => Loc.F("Bt.ReadyText", r.Radios[0].Manufacturer),
            BluetoothVerdict.Old => Loc.T("Bt.OldText"),
            _ => Loc.T("Bt.NoneText"),
        });
        foreach (var g in r.GamingAdapters) sb.Append(' ').Append(Loc.F("Bt.Adapter", g.Vendor, g.Product));
        BluetoothText = sb.ToString();
    }

    public void Dispose()
    {
        Loc.Changed -= OnLanguageChanged;
        _toastTimer.Stop();
        _slowTimer.Stop();
    }
}
