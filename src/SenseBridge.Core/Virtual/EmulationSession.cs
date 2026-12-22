using System.Runtime.Versioning;
using SenseBridge.Devices;
using SenseBridge.Mapping;
using SenseBridge.Protocol;
using SenseBridge.Virtual.UsbIp;
using Serilog;

namespace SenseBridge.Virtual;

/// <summary>How games see a controller (SPEC §10.2, §10.3).</summary>
public enum EmulationMode : byte
{
    Off = 0,
    Xbox360 = 1,
    DualShock4 = 2,

    /// <summary>A wired DualSense with its sound device (Phase 5 prototype, SPEC §10.3).</summary>
    DualSense = 3,
}

/// <summary>What a game sends back through the virtual controller.</summary>
public interface IGameFeedback
{
    /// <summary>Large (left, low frequency) and small (right) motor, 0–255.</summary>
    void Rumble(byte large, byte small);

    /// <summary>A DualShock 4 game set the lightbar.</summary>
    void Lightbar(byte r, byte g, byte b);

    /// <summary>A game wrote to the virtual DualSense: triggers, lights and rumble, whichever it marked valid.</summary>
    void DualSense(in DualSenseGameOutput output);

    /// <summary>Emulation ended: the game's rumble and lightbar no longer apply.</summary>
    void Clear();
}

/// <summary>
/// One controller presented to games as a virtual Xbox 360 or DualShock 4 (SPEC §10.2; ARCHITECTURE.md "Virtual
/// devices"): the real controller is hidden with HidHide (when installed), each input report is turned into the
/// virtual pad's report and served over USB/IP to usbip-win2, and the game's rumble and lightbar come back through
/// <see cref="IGameFeedback"/>. Dispose undoes all of it; if the process dies instead, the driver drops the device when
/// the connection breaks and the journal restores HidHide.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class EmulationSession : IInputSink, IDisposable
{
    private readonly ControllerSession _controller;
    private readonly HidHideService? _hidHide;
    private readonly IGameFeedback _feedback;
    private readonly UsbIpServer _server;
    private readonly DualShock4Device? _ds4;
    private readonly DualSenseDevice? _dualSense;
    private readonly byte[] _raw = new byte[Diagnostics.ReportRing.SlotSize];
    private readonly byte[] _report = new byte[64];
    private XusbState _pad, _sent;
    private bool _hasSent;
    private byte _counter;
    private HidHideLease? _hidHideLease;
    private int _vhciPort;
    private int _disposed;
    private bool _ownSink;

    private EmulationSession(ControllerSession controller, EmulationMode mode, HidHideService? hidHide, int slot,
        IGameFeedback feedback)
    {
        _controller = controller;
        _hidHide = hidHide;
        _feedback = feedback;
        Mode = mode;
        VirtualUsbDevice device;
        if (mode == EmulationMode.DualSense)
        {
            _dualSense = new DualSenseDevice(slot, controller.ReadFeature);
            _dualSense.Output += output => _feedback.DualSense(output);
            device = _dualSense;
        }
        else if (mode == EmulationMode.DualShock4)
        {
            _ds4 = new DualShock4Device(slot, controller.Calibration);
            _ds4.Output += output =>
            {
                if (output.HasRumble) _feedback.Rumble(output.Large, output.Small);
                if (output.HasLightbar) _feedback.Lightbar(output.R, output.G, output.B);
            };
            device = _ds4;
        }
        else
        {
            var x360 = new Xbox360Device(slot);
            x360.Rumble += _feedback.Rumble;
            x360.Player += player => Log.Information("Virtual Xbox 360 for {Kind} is player {Player}", controller.Kind, player + 1);
            device = x360;
        }
        Name = device.Name;
        _server = new UsbIpServer(device, UsbIpServer.NewBusId(), slot);
        _server.Disconnected += () =>
        {
            Log.Warning("Virtual {Device} for {Kind} was detached", Name, controller.Kind);
            Detached?.Invoke();
        };
    }

    /// <summary>Raised when the driver drops the virtual device (on the connection thread).</summary>
    public event Action? Detached;

    public EmulationMode Mode { get; }

    /// <summary>"Xbox 360 controller", "DualShock 4" or "DualSense", for logs.</summary>
    public string Name { get; }

    /// <summary>The virtual DualSense's sound counters, or null for other modes.</summary>
    public VirtualAudioStats? Audio => _dualSense?.Audio;

    /// <summary>The virtual DualSense's device, for taps on its sound (the CLI's WAV recording).</summary>
    public DualSenseDevice? DualSenseDevice => _dualSense;

    /// <summary>Isochronous URB counters of the USB/IP connection.</summary>
    public (long Completed, long MadeUp, long Restarts) IsoStats => _server.IsoStats;

    /// <summary>The real controller is hidden from games.</summary>
    public bool Hidden => _hidHideLease is not null;

    /// <summary>
    /// Starts emulating. <paramref name="slot"/> (1–8) makes the bus id, serial and MAC unique per controller.
    /// <paramref name="allowedExe"/> keeps seeing the hidden controller (the process that reads it). With
    /// <paramref name="ownSink"/> the session reads the controller itself; otherwise the caller feeds
    /// <see cref="OnInput"/> (the host maps input first). Throws with a plain message when usbip-win2 is missing or
    /// cannot attach; nothing is left changed then.
    /// </summary>
    public static EmulationSession Start(ControllerSession controller, EmulationMode mode, HidHideService? hidHide,
        string allowedExe, int slot, IGameFeedback feedback, bool ownSink = true)
    {
        if (mode == EmulationMode.Off) throw new ArgumentOutOfRangeException(nameof(mode));
        var state = UsbIpWin2.State(out var version);
        if (state != UsbIpWin2State.Ready)
            throw new InvalidOperationException(state switch
            {
                UsbIpWin2State.NotInstalled => "usbip-win2 is not installed.",
                UsbIpWin2State.Refused => $"usbip-win2 {version} is known to be unsafe. Install a newer release.",
                _ => $"usbip-win2 {version} is a release SenseBridge does not know yet.",
            });

        var session = new EmulationSession(controller, mode, hidHide, slot, feedback) { _ownSink = ownSink };
        try
        {
            session.Begin(allowedExe);
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    private void Begin(string allowedExe)
    {
        // Throws HidHideBusyException while another program holds HidHide: no emulation then, or games see two pads.
        if (_hidHide is not null && Win32Device.InstanceIdOfInterface(_controller.Path) is { } instance)
        {
            _hidHideLease = _hidHide.Hide([instance], allowedExe);
            if (_hidHideLease is null) Log.Warning("HidHide is not installed: games will also see the real controller");
        }

        // The current state first, so the driver's first request is answered at once.
        OnInput(_controller.GetState());
        if (_ownSink) _controller.InputSink = this;
        _vhciPort = UsbIpWin2.Attach(_server.BusId, _server.Port);
        Log.Information("Virtual {Device} for {Kind} plugged in (usbip-win2 port {Port}, hidden: {Hidden})", Name,
            _controller.Kind, _vhciPort, Hidden);
    }

    /// <summary>
    /// Controller read thread, no allocations: <paramref name="state"/> is what the virtual controller shows, in
    /// DualSense terms (the host has mapped it already). The Xbox 360 pad takes buttons by position and reports only
    /// changes, like a real one; the DualShock 4 streams every report, as Sony pads do.
    /// </summary>
    public void OnInput(in ControllerState state)
    {
        if (_dualSense is not null)
        {
            // The real controller's own report, with the mapped controls written over it.
            var n = _controller.Reports.CopyLatest(Diagnostics.ReportDirection.In, _raw);
            DualSenseReport.WriteInput(_raw.AsSpan(0, n), state, _counter++, _report);
            _dualSense.SetLatest(_report.AsSpan(0, DualSenseReport.InputLength));
            _server.SubmitInput(_report.AsSpan(0, DualSenseReport.InputLength));
            return;
        }
        if (_ds4 is not null)
        {
            Ds4Report.WriteInput(state, _counter++, _report);
            _ds4.SetLatest(_report.AsSpan(0, Ds4Report.InputLength));
            _server.SubmitInput(_report.AsSpan(0, Ds4Report.InputLength));
            return;
        }
        DefaultMapping.ToXusb(state, ref _pad);
        if (_hasSent && _pad == _sent) return;
        _sent = _pad;
        _hasSent = true;
        XusbReport.WriteInput(_pad, _report);
        _server.SubmitInput(_report.AsSpan(0, XusbReport.InputLength));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (ReferenceEquals(_controller.InputSink, this)) _controller.InputSink = null;
        if (_vhciPort > 0)
        {
            try
            {
                UsbIpWin2.Detach(_vhciPort);
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException)
            {
                Log.Debug(ex, "usbip-win2 detach; closing the server drops the device anyway");
            }
        }
        _server.Dispose();
        _feedback.Clear();
        if (_hidHideLease is not null && _hidHide is not null && !_hidHide.Restore(_hidHideLease))
            Log.Error("HidHide could not be restored now; the journal keeps the entry for exit, next start or Panic restore");
        Log.Information("Virtual {Device} for {Kind} unplugged", Name, _controller.Kind);
    }
}
