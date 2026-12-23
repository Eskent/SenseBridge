using System.Diagnostics;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SenseBridge.App.Localization;
using SenseBridge.App.Services;
using SenseBridge.Diagnostics;
using SenseBridge.Virtual;

namespace SenseBridge.App.ViewModels;

/// <summary>A way games can see the controller.</summary>
public sealed class EmulationModeOption(EmulationMode mode) : LocalizedObject
{
    public EmulationMode Mode { get; } = mode;
    public string Name => Loc.T($"Emulation.Mode.{Mode}");
}

/// <summary>A driver emulation needs: what it does, whether it is there, and its official download page.</summary>
public sealed class DriverCard(string key, string product, string url, DriverStatus? status) : LocalizedObject
{
    public string Product { get; } = product;
    public string Purpose => Loc.T($"Emulation.Driver.{key}");
    public bool Installed { get; } = status?.Installed == true;
    public string Status => Installed ? Loc.F("Drivers.Installed", status!.Version ?? "") : Loc.T("Drivers.NotInstalled");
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

    private readonly ProfileLibrary _profiles;
    private bool _syncing;

    public VirtualDevicesViewModel(ShellViewModel shell, ProfileLibrary profiles)
    {
        Shell = shell;
        _profiles = profiles;
        Modes = [new(EmulationMode.Off), new(EmulationMode.Xbox360), new(EmulationMode.DualShock4), new(EmulationMode.DualSense)];
        shell.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(ShellViewModel.SelectedDevice)) return;
            Busy = false;
            Sync();
        };
        shell.EmulationChanged += (device, _) =>
        {
            if (ReferenceEquals(shell.Session, device)) Busy = false;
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
    [ObservableProperty] private IReadOnlyList<DriverCard> _drivers = [];

    /// <summary>A real controller is selected (demo mode has none to stand in for).</summary>
    public bool CanEmulate => Shell.SelectedDevice is { Session.IsSimulated: false };

    partial void OnSelectedModeChanged(EmulationModeOption? value)
    {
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
            EmulationMode.Off => Loc.T("Emulation.StatusOff"),
            _ => Loc.F("Emulation.StatusOn", Loc.T($"Emulation.Device.{device.Emulation}")) + " " +
                 Loc.T(device.Hidden ? "Emulation.Hidden" : "Emulation.NotHidden"),
        };
    }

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
        var found = DriverCheck.Run();
        Drivers =
        [
            new("UsbIp", "usbip-win2", UsbIpPage, found.FirstOrDefault(d => d.Service == "usbip2_ude")),
            new("HidHide", "HidHide", HidHidePage, found.FirstOrDefault(d => d.Service == "HidHide")),
        ];
    }

    [RelayCommand]
    private static void OpenPage(DriverCard card) =>
        Process.Start(new ProcessStartInfo(card.Url) { UseShellExecute = true });
}
