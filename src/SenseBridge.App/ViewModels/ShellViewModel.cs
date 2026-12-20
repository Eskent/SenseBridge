using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SenseBridge.App.Services;
using SenseBridge.Devices;
using SenseBridge.Diagnostics;
using SenseBridge.Ipc;
using SenseBridge.Logging;
using SenseBridge.Protocol;
using SenseBridge.Settings;
using Wpf.Ui.Controls;

namespace SenseBridge.App.ViewModels;

/// <summary>A navigation entry. Pages from later phases are listed with an honest "coming in phase N" page.</summary>
public sealed partial class NavItem(string key, string title, SymbolRegular icon, int? phase = null, string? blurb = null) : ObservableObject
{
    public string Key { get; } = key;
    public string Title { get; } = title;
    public SymbolRegular Icon { get; } = icon;

    /// <summary>Phase that brings this page (SPEC §13), or null when it is available now.</summary>
    public int? Phase { get; } = phase;

    /// <summary>What the page will do, shown on its placeholder.</summary>
    public string? Blurb { get; } = blurb;

    public string? Badge => Phase is null ? null : "soon";

    [ObservableProperty] private bool _isSelected;
}

/// <summary>One connected controller in the header switcher and on Home.</summary>
public sealed partial class DeviceItemViewModel(IControllerView session) : ObservableObject
{
    public IControllerView Session { get; } = session;
    public string Title => ShellViewModel.KindName(Session.Kind);
    public string TransportText => (Session.Transport == Transport.Usb ? "USB" : "Bluetooth") + (Session.IsSimulated ? " · demo" : "");
    public SymbolRegular TransportIcon => Session.Transport == Transport.Usb ? SymbolRegular.UsbStick24 : SymbolRegular.Bluetooth24;

    [ObservableProperty] private int _battery;
    [ObservableProperty] private bool _isCharging;
    [ObservableProperty] private string _batteryText = "";

    /// <summary>Refreshes battery fields (about twice a second).</summary>
    public void Refresh()
    {
        var st = Session.GetState();
        Battery = st.BatteryPercent;
        IsCharging = st.Charging is ChargingState.Charging;
        BatteryText = st.Charging switch
        {
            ChargingState.Charging => "Charging",
            ChargingState.Full => "Fully charged",
            _ => "On battery",
        };
    }
}

/// <summary>
/// The window frame: controllers, selection, navigation, notices and system checks shared by all pages.
/// Host events arrive on the pipe reader thread and are marshalled to the UI thread here.
/// </summary>
public sealed partial class ShellViewModel : ObservableObject, IDisposable
{
    private readonly HostClient _host;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private readonly DispatcherTimer _slowTimer = new(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(500) };
    private int _slowTicks;

    public ShellViewModel(HostClient host, SettingsStore settings, StartupInfo startup)
    {
        _host = host;
        Settings = settings;
        Startup = startup;
        _dispatcher = Dispatcher.CurrentDispatcher;

        NavItems =
        [
            new("home", "Home", SymbolRegular.Home24),
            new("lighting", "Lighting", SymbolRegular.Lightbulb24),
            new("triggers", "Triggers", SymbolRegular.Games24, 6,
                "A large L2/R2 view with effect zones and a force graph, effect cards with presets, and a live preview on the controller. Until then, triggers can be tried in Lab."),
            new("haptics", "Haptics", SymbolRegular.PhoneVibrate24, 6,
                "HD haptics from system sound, one app or files, with a live spectrum, equaliser, gain and a latency meter."),
            new("mapping", "Mapping", SymbolRegular.XboxController24, 4,
                "Click a button on the drawing to remap it; stick curves with a live dot; gyro to mouse or stick; touchpad zones."),
            new("profiles", "Profiles", SymbolRegular.Layer24, 4,
                "Profile cards with tags, automatic switching by game, import and export."),
            new("virtual", "Virtual devices", SymbolRegular.PlugConnected24, 4,
                "Xbox 360, DualShock 4 or Virtual DualSense for games, hiding the real controller, driver status and Panic restore."),
            new("mods", "Mods & API", SymbolRegular.PuzzlePiece24, 8,
                "Run mods made for DSX unchanged (UDP 6969), plus WebSocket, CLI and DSU for emulators."),
            new("lab", "Lab", SymbolRegular.Beaker24),
        ];
        SettingsItem = new NavItem("settings", "Settings", SymbolRegular.Settings24);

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

        foreach (var d in _host.Devices) OnConnected(d);
        IsDemo = _host.IsDemo;
        VersionText = $"v{AppInfo.Version}";

        if (startup.PreviousRunCrashed)
        {
            CrashBannerText = startup.RolledBack > 0
                ? $"SenseBridge did not close properly last time. {startup.RolledBack} system change(s) were undone. A diagnostics zip helps find the cause."
                : "SenseBridge did not close properly last time. A diagnostics zip helps find the cause.";
            IsCrashBannerOpen = true;
        }
        Navigate("home");
        CheckConflicts();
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
    [ObservableProperty] private bool _isErrorOpen;
    [ObservableProperty] private string _errorTitle = "";
    [ObservableProperty] private string _errorMessage = "";
    [ObservableProperty] private bool _isCrashBannerOpen;
    [ObservableProperty] private string _crashBannerText = "";

    [ObservableProperty] private bool _bluetoothKnown;
    [ObservableProperty] private bool _bluetoothProblem;
    [ObservableProperty] private string _bluetoothTitle = "Checking Bluetooth…";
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

    [RelayCommand]
    public void Navigate(string key)
    {
        var item = key == SettingsItem.Key ? SettingsItem : NavItems.FirstOrDefault(n => n.Key == key);
        if (item is null || item == CurrentPage) return;
        foreach (var n in NavItems) n.IsSelected = n == item;
        SettingsItem.IsSelected = item == SettingsItem;
        CurrentPage = item;
        Navigated?.Invoke(item);
    }

    [RelayCommand]
    private void ToggleNav() => IsNavCollapsed = !IsNavCollapsed;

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
        if (++_slowTicks % 10 == 0) CheckConflicts(); // every 5 s
    }

    private void CheckConflicts()
    {
        var found = ConflictCheck.Run();
        HasConflicts = found.Count > 0;
        if (found.Count > 0)
        {
            ConflictTitle = found.Count == 1 ? $"{found[0].Name} is running" : $"{string.Join(", ", found.Select(f => f.Name))} are running";
            ConflictText = found[0].Advice;
        }
        SteamRunning = ConflictCheck.SteamRunning();
    }

    // ── Notices ────────────────────────────────────────────────────────────

    private void OnNotice(NoticeKind kind, string? title, string? text, string? path)
    {
        switch (kind, title)
        {
            case (NoticeKind.Saved, "session"):
                ShowToast($"Session log saved · {text} reports", path);
                break;
            case (NoticeKind.Saved, "diagnostics"):
                ShowToast("Diagnostics saved. Personal data is masked; nothing was sent.", path);
                IsCrashBannerOpen = false;
                break;
            case (NoticeKind.Info, "panic-restore"):
                ShowToast("Panic restore done: every system change SenseBridge made is undone.", null);
                break;
            case (NoticeKind.Error, _):
                ShowError(title ?? "Error", (text ?? "") + ". Close other controller apps (Steam with PlayStation support, DS4Windows, DSX) and reconnect.");
                break;
            default:
                ShowToast(title ?? "", path);
                break;
        }
    }

    public void ShowToast(string text, string? path)
    {
        ToastText = text;
        ToastPath = path;
        IsToastOpen = true;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void ShowError(string title, string message)
    {
        ErrorTitle = title;
        ErrorMessage = message;
        IsErrorOpen = true;
    }

    [RelayCommand]
    private void DismissError() => IsErrorOpen = false;

    [RelayCommand]
    private void DismissCrashBanner() => IsCrashBannerOpen = false;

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
        BluetoothTitle = "Checking Bluetooth…";
        _host.RefreshBluetooth();
    }

    [RelayCommand]
    private void PanicRestore() => _host.PanicRestore();

    private void ShowBluetooth(BluetoothSummary r)
    {
        BluetoothKnown = true;
        BluetoothProblem = r.Verdict != BluetoothVerdict.Ok;
        BluetoothTitle = r.Verdict switch
        {
            BluetoothVerdict.Ok => $"Bluetooth {r.Radios[0].Version} ready",
            BluetoothVerdict.Old => "Old Bluetooth radio",
            _ => "No PC Bluetooth",
        };
        var sb = new StringBuilder();
        sb.Append(r.Verdict switch
        {
            BluetoothVerdict.Ok => $"{r.Radios[0].Manufacturer} radio. A DualSense can connect without a cable.",
            BluetoothVerdict.Old => "It may work, but HD haptics over Bluetooth will likely stutter. Bluetooth 5.x is recommended.",
            _ => "Wireless needs the PC's own Bluetooth: a Bluetooth 5.x USB dongle or a PCIe card. The USB cable works now.",
        });
        foreach (var g in r.GamingAdapters)
            sb.Append(CultureInfo.InvariantCulture, $" Found {g.Vendor} {g.Product}: it pairs the controller itself, so Windows never sees a DualSense through it.");
        BluetoothText = sb.ToString();
    }

    public void Dispose()
    {
        _toastTimer.Stop();
        _slowTimer.Stop();
    }
}
