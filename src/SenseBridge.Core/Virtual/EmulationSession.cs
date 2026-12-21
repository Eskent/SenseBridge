using System.Runtime.Versioning;
using SenseBridge.Devices;
using SenseBridge.Mapping;
using SenseBridge.Protocol;
using SenseBridge.Virtual.UsbIp;
using Serilog;

namespace SenseBridge.Virtual;

/// <summary>How games see a controller (SPEC §10.2). Virtual DualSense arrives with Phase 5.</summary>
public enum EmulationMode : byte
{
    Off = 0,
    Xbox360 = 1,
}

/// <summary>
/// One controller presented to games as a virtual Xbox 360 pad (SPEC §10.2; ARCHITECTURE.md "Virtual devices"): the
/// real controller is hidden with HidHide (when installed), each input report is mapped and served over USB/IP to
/// usbip-win2, and the game's rumble comes back through a callback. Dispose undoes all of it; if the
/// process dies instead, the driver drops the device when the connection breaks and the journal restores HidHide.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class EmulationSession : IInputSink, IDisposable
{
    private readonly ControllerSession _controller;
    private readonly HidHideService? _hidHide;
    private readonly UsbIpServer _server;
    private readonly Xbox360Device _device;
    private readonly Action<byte, byte> _rumble;
    private readonly byte[] _report = new byte[XusbReport.InputLength];
    private XusbState _pad, _sent;
    private bool _hasSent;
    private string? _hidHideEntry;
    private int _vhciPort;
    private int _disposed;

    private EmulationSession(ControllerSession controller, HidHideService? hidHide, int slot, Action<byte, byte> rumble)
    {
        _controller = controller;
        _hidHide = hidHide;
        _rumble = rumble;
        _device = new Xbox360Device(slot);
        _device.Rumble += (large, small) => _rumble(large, small);
        _device.Player += player => Log.Information("Virtual Xbox 360 for {Kind} is player {Player}", controller.Kind, player + 1);
        _server = new UsbIpServer(_device, $"1-{slot}", slot);
        _server.Disconnected += () =>
        {
            Log.Warning("Virtual Xbox 360 for {Kind} was detached", controller.Kind);
            Detached?.Invoke();
        };
    }

    /// <summary>Raised when the driver drops the virtual device (on the connection thread).</summary>
    public event Action? Detached;

    /// <summary>The real controller is hidden from games.</summary>
    public bool Hidden => _hidHideEntry is not null;

    /// <summary>
    /// Starts emulating. <paramref name="slot"/> (1–8) makes the bus id and serial unique per controller.
    /// <paramref name="allowedExe"/> keeps seeing the hidden controller (the process that reads it). Throws with a
    /// plain message when usbip-win2 is missing or cannot attach; nothing is left changed then.
    /// </summary>
    public static EmulationSession Start(ControllerSession controller, HidHideService? hidHide, string allowedExe, int slot,
        Action<byte, byte> rumble)
    {
        var state = UsbIpWin2.State(out var version);
        if (state != UsbIpWin2State.Ready)
            throw new InvalidOperationException(state switch
            {
                UsbIpWin2State.NotInstalled => "usbip-win2 is not installed.",
                UsbIpWin2State.Refused => $"usbip-win2 {version} is known to be unsafe. Install a newer release.",
                _ => $"usbip-win2 {version} is a release SenseBridge does not know yet.",
            });

        var session = new EmulationSession(controller, hidHide, slot, rumble);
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
        if (_hidHide is { Available: true } && Win32Device.InstanceIdOfInterface(_controller.Path) is { } instance)
            _hidHideEntry = _hidHide.Hide([instance], allowedExe);
        else if (_hidHide is not null)
            Log.Warning("HidHide is not installed: games will also see the real controller");

        // The current state first, so the driver's first request is answered at once.
        OnInput(_controller.GetState());
        _controller.InputSink = this;
        _vhciPort = UsbIpWin2.Attach(_server.BusId, _server.Port);
        Log.Information("Virtual Xbox 360 for {Kind} plugged in (usbip-win2 port {Port}, hidden: {Hidden})", _controller.Kind,
            _vhciPort, Hidden);
    }

    /// <summary>Controller read thread: map, and send only when something changed (like a real Xbox 360 pad).</summary>
    public void OnInput(in ControllerState state)
    {
        DefaultMapping.ToXusb(state, ref _pad);
        if (_hasSent && _pad == _sent) return;
        _sent = _pad;
        _hasSent = true;
        XusbReport.WriteInput(_pad, _report);
        _server.SubmitInput(_report);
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
        _rumble(0, 0);
        if (_hidHideEntry is not null && _hidHide is not null && !_hidHide.Restore(_hidHideEntry))
            Log.Error("HidHide could not be restored now; the journal keeps the entry for exit, next start or Panic restore");
        Log.Information("Virtual Xbox 360 for {Kind} unplugged", _controller.Kind);
    }
}
