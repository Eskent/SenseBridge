using System.Diagnostics;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SenseBridge.App.Localization;
using SenseBridge.App.Services;
using SenseBridge.Diagnostics;
using SenseBridge.Virtual;
using SenseBridge.Virtual.UsbIp;

namespace SenseBridge.App.ViewModels;

/// <summary>A way games can see the controller.</summary>
public sealed class EmulationModeOption(EmulationMode mode) : LocalizedObject
{
    public EmulationMode Mode { get; } = mode;
    public string Name => Loc.T($"Emulation.Mode.{Mode}");
}

/// <summary>Whether SenseBridge can use an installed driver.</summary>
public enum DriverState
{
    NotInstalled,
    Ready,
    /// <summary>A release its author calls unsafe.</summary>
    Unsafe,
    /// <summary>A release SenseBridge does not know yet: emulation stays off rather than guess.</summary>
    Untested,
}

/// <summary>
/// A driver emulation needs: what it does, the version checked with SenseBridge, what installing it involves, whether
/// it is there, and its official download page.
/// </summary>
public sealed class DriverCard(string key, string product, string url, string verified, DriverState state, string? version) : LocalizedObject
{
    public string Product { get; } = product;
    public string Purpose => Loc.T($"Emulation.Driver.{key}");

    /// <summary>Restart, USB devices stopping for a moment, whether it can be left out.</summary>
    public string Note => Loc.T($"Emulation.DriverNote.{key}");

    public string VerifiedText => Loc.F("Emulation.Verified", verified);
    public bool Installed => state != DriverState.NotInstalled;
    public bool Ready => state == DriverState.Ready;
    public bool Problem => state is DriverState.Unsafe or DriverState.Untested;
    public string Status => state switch
    {
        DriverState.Ready => Loc.F("Drivers.Installed", version ?? ""),
        DriverState.Unsafe => Loc.F("Emulation.DriverUnsafe", version ?? "", verified),
        DriverState.Untested => Loc.F("Emulation.DriverUntested", version ?? "", verified),
        _ => Loc.T("Drivers.NotInstalled"),
    };
    public string Url { get; } = url;
}

/// <summary>
/// Virtual devices (SPEC §10.2, Phase 4): how games see the controllers — as they are, as Xbox 360 controllers or as
/// DualShock 4s — the drivers that needs, and Panic restore. The choice belongs to the active profile, so a game's
/// profile can bring its own. SenseBridge never installs drivers itself: the buttons open their official pages
/// (a project decision: no network in the app, no installer helper with administrator rights).
/// </summary>
public sealed partial class VirtualDevicesViewModel : ObservableObject
{
    private const string HidHidePage = "https://github.com/nefarius/HidHide/releases";
    private const string UsbIpPage = "https://github.com/vadimgrn/usbip-win2/releases";

    // The releases SenseBridge was checked with on hardware (docs/PROTOCOL.md 12.2, 12.4: [LAB]).
    private const string UsbIpVerified = "0.9.8.1";
    private const string HidHideVerified = "1.5.230";

    private readonly ProfileLibrary _profiles;
    private readonly bool _capture;
    private bool _syncing;
    private bool _answered; // the host has said how this controller's emulation went

    public VirtualDevicesViewModel(ShellViewModel shell, ProfileLibrary profiles, StartupInfo startup)
    {
        _capture = startup.Capture is not null;
        Shell = shell;
        _profiles = profiles;
        Modes = [new(EmulationMode.Off), new(EmulationMode.Xbox360), new(EmulationMode.DualShock4), new(EmulationMode.DualSense)];
        shell.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(ShellViewModel.SelectedDevice)) return;
            Busy = false;
            _answered = false;
            Sync();
        };
        shell.EmulationChanged += (device, _) =>
        {
            if (ReferenceEquals(shell.Session, device))
            {
                Busy = false;
                _answered = true;
            }
            Sync();
        };
        profiles.Changed += Sync;
        Loc.Changed += UpdateStatus;
        CheckDrivers();
        Sync();
    }

    /// <summary>"Saved in the profile …": where the choice goes.</summary>
    [ObservableProperty] private string _profileText = "";

    public ShellViewModel Shell { get; }

    public IReadOnlyList<EmulationModeOption> Modes { get; }

    [ObservableProperty] private EmulationModeOption? _selectedMode;
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private string _status = "";

    /// <summary>
    /// Games see the real controller, but the profile still asks for a virtual one (a failed start, Panic restore), so it
    /// comes back later. The choice already shows "Real controller", and choosing it again changes nothing: a button does.
    /// </summary>
    [ObservableProperty] private bool _profileWaits;
    [ObservableProperty] private IReadOnlyList<DriverCard> _drivers = [];
    [ObservableProperty] private DriverCard? _usbIp;
    [ObservableProperty] private DriverCard? _hidHide;

    /// <summary>Step 3 is done: games see a virtual controller.</summary>
    public bool ModeChosen => SelectedMode is { Mode: not EmulationMode.Off };

    /// <summary>Step 4 is done: the last check found what was chosen.</summary>
    public bool Checked => CheckText is not null && CheckOk;

    partial void OnCheckTextChanged(string? value) => OnPropertyChanged(nameof(Checked));

    partial void OnCheckOkChanged(bool value) => OnPropertyChanged(nameof(Checked));

    /// <summary>A real controller is selected (demo mode has none to stand in for).</summary>
    public bool CanEmulate => Shell.SelectedDevice is { Session.IsSimulated: false };

    partial void OnSelectedModeChanged(EmulationModeOption? value)
    {
        OnPropertyChanged(nameof(ModeChosen));
        if (_syncing || value is null || Shell.Session is not { } session) return;
        if (session is RemoteController remote && remote.Emulation == value.Mode) return;
        Busy = true;
        // Saved even when it is the same as the file says: then the host tries again (after a failure or Panic restore).
        _profiles.Edit(_profiles.ActiveId, p => p.Emulation = value.Mode, retryEmulation: true);
    }

    /// <summary>
    /// Shows what the host says, not what was clicked: a failed start falls back to "as it is". While a start runs the
    /// click stays, because WPF ignores a value changed back during its own click, and the host's answer then would
    /// find nothing to change (the chip kept showing the failed mode).
    /// </summary>
    private void Sync()
    {
        if (!Busy)
        {
            _syncing = true;
            var mode = (Shell.Session as RemoteController)?.Emulation ?? EmulationMode.Off;
            SelectedMode = Modes.First(m => m.Mode == mode);
            _syncing = false;
        }
        OnPropertyChanged(nameof(CanEmulate));
        UpdateStatus();
    }

    private void UpdateStatus()
    {
        ProfileText = Loc.F("Emulation.SavedInProfile", _profiles.Active.Name);
        var wanted = _profiles.Active.Profile.Emulation;
        ProfileWaits = _answered && !Busy && wanted != EmulationMode.Off &&
            Shell.Session is RemoteController { IsSimulated: false, Emulation: EmulationMode.Off };
        if (Shell.Session is not RemoteController device)
        {
            Status = Loc.T("Emulation.NoController");
            return;
        }
        if (device.IsSimulated)
        {
            Status = Loc.T("Emulation.DemoNote");
            return;
        }
        Status = device.Emulation switch
        {
            EmulationMode.Off when ProfileWaits => Loc.F("Emulation.StatusWaiting", Modes.First(m => m.Mode == wanted).Name),
            EmulationMode.Off => Loc.T("Emulation.StatusOff"),
            _ => Loc.F("Emulation.StatusOn", Loc.T($"Emulation.Device.{device.Emulation}")) + " " +
                 Loc.T(device.Hidden ? "Emulation.Hidden" : "Emulation.NotHidden"),
        };
    }

    [RelayCommand]
    private void KeepReal() => _profiles.Edit(_profiles.ActiveId, p => p.Emulation = EmulationMode.Off);

    // ── Check: what another program sees ──

    [ObservableProperty] private string? _checkText;
    [ObservableProperty] private bool _checkOk;
    [ObservableProperty] private bool _checking;

    /// <summary>Runs <c>sensebridge emulation-check</c>: a separate process, not on HidHide's allow list, sees what a game sees.</summary>
    [RelayCommand]
    private async Task Check()
    {
        if (Checking) return;
        Checking = true;
        CheckText = null;
        var mode = (Shell.Session as RemoteController)?.Emulation ?? EmulationMode.Off;
        var result = await Task.Run(RunProbe).ConfigureAwait(true);
        Checking = false;
        if (result is null)
        {
            CheckOk = false;
            CheckText = Loc.T("Emulation.CheckFailed");
            return;
        }
        var device = mode == EmulationMode.Off ? "" : Loc.T($"Emulation.Device.{mode}");
        var verdict = EmulationProbe.Judge(mode, result);
        CheckOk = verdict is EmulationVerdict.Ok or EmulationVerdict.AsItIs;
        CheckText = verdict switch
        {
            EmulationVerdict.Ok => Loc.F("Emulation.CheckOk", device),
            EmulationVerdict.AsItIs => Loc.T("Emulation.CheckAsItIs"),
            EmulationVerdict.BothVisible => Loc.F("Emulation.CheckBoth", device),
            _ => Loc.T("Emulation.CheckMissing"),
        };
    }

    private static EmulationProbeResult? RunProbe()
    {
        var cli = Path.Combine(AppContext.BaseDirectory, "sensebridge.exe");
        if (!File.Exists(cli)) return null;
        try
        {
            using var process = Process.Start(new ProcessStartInfo(cli, "emulation-check")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true,
            });
            if (process is null) return null;
            var line = process.StandardOutput.ReadLine();
            if (!process.WaitForExit(10_000)) process.Kill();
            return line is null ? null : EmulationProbeResult.FromJson(line);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            Serilog.Log.Warning(ex, "The emulation check could not run");
            return null;
        }
    }

    [RelayCommand]
    private void CheckDrivers()
    {
        if (_capture)
        {
            // Pictures for the README show the checked releases, not the drivers of the PC that took them.
            UsbIp = new("UsbIp", "usbip-win2", UsbIpPage, UsbIpVerified, DriverState.Ready, UsbIpVerified);
            HidHide = new("HidHide", "HidHide", HidHidePage, HidHideVerified, DriverState.Ready, HidHideVerified);
            Drivers = [UsbIp, HidHide];
            return;
        }
        var found = DriverCheck.Run();
        var hidHide = found.FirstOrDefault(d => d.Service == "HidHide");
        // usbip-win2: the request layout depends on the release, so "installed" is not enough (UsbIpWin2.State).
        var usbIpState = UsbIpWin2State.NotInstalled;
        Version? usbIpVersion = null;
        if (OperatingSystem.IsWindows()) usbIpState = UsbIpWin2.State(out usbIpVersion);
        UsbIp = new("UsbIp", "usbip-win2", UsbIpPage, UsbIpVerified, usbIpState switch
        {
            UsbIpWin2State.Ready => DriverState.Ready,
            UsbIpWin2State.Refused => DriverState.Unsafe,
            UsbIpWin2State.UnknownRelease => DriverState.Untested,
            _ => DriverState.NotInstalled,
        }, usbIpVersion?.ToString());
        HidHide = new("HidHide", "HidHide", HidHidePage, HidHideVerified,
            hidHide?.Installed == true ? DriverState.Ready : DriverState.NotInstalled, hidHide?.Version);
        Drivers = [UsbIp, HidHide];
    }

    [RelayCommand]
    private static void OpenPage(DriverCard card) =>
        Process.Start(new ProcessStartInfo(card.Url) { UseShellExecute = true });
}
