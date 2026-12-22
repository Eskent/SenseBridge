using SenseBridge.Diagnostics;
using SenseBridge.Hid;
using SenseBridge.Protocol;

namespace SenseBridge.Devices;

/// <summary>Where controllers come from: real HID devices or a recorded session.</summary>
public interface IDeviceSource
{
    IReadOnlyList<HidDeviceInfo> Enumerate();

    IHidDevice Open(HidDeviceInfo info);
}

/// <summary>
/// Real Sony controllers via hidapi (PROTOCOL.md §1). SenseBridge's own virtual DualShock 4 (Phase 4) is skipped:
/// reading it back would feed the controller its own output.
/// </summary>
public sealed class HidApiDeviceSource : IDeviceSource
{
    public IReadOnlyList<HidDeviceInfo> Enumerate() =>
        HidApi.Enumerate(SonyIds.Vendor)
            .Where(d => SonyIds.KindOf(d.ProductId) is not null && !Virtual.VirtualIds.IsOurs(d.SerialNumber))
            .ToList();

    public IHidDevice Open(HidDeviceInfo info) => HidApi.Open(info);
}

/// <summary>
/// One virtual controller that replays a session log in real time, in a loop (SPEC §4.4, demo mode). Its cable can be
/// pulled and plugged back (<see cref="Unplug"/>, <see cref="Plug"/>) to test disconnects without hardware.
/// </summary>
public sealed class SimulatedDeviceSource : IDeviceSource
{
    private readonly SessionLog _log;
    private readonly HidDeviceInfo _info;
    private SimulatedHidDevice? _open;
    private SimulatedHidDevice? _last;
    private volatile bool _present = true;

    public SimulatedDeviceSource(string sessionLogPath)
        : this(SessionLog.Load(sessionLogPath), System.IO.Path.GetFileName(sessionLogPath))
    {
    }

    /// <param name="log">The recorded input reports to replay.</param>
    /// <param name="name">Makes the device path unique, so several sources stand for several controllers.</param>
    public SimulatedDeviceSource(SessionLog log, string name)
    {
        ArgumentNullException.ThrowIfNull(log);
        _log = log;
        var pid = _log.Kind switch
        {
            ControllerKind.DualSenseEdge => SonyIds.DualSenseEdge,
            ControllerKind.DualShock4 => SonyIds.DualShock4V2,
            _ => SonyIds.DualSense,
        };
        _info = new HidDeviceInfo($"sim://{name}", SonyIds.Vendor, pid,
            "SIMULATED", "SenseBridge", "Simulated controller", 1, 5, -1,
            _log.Transport == Transport.Bluetooth ? HidBusType.Bluetooth : HidBusType.Usb);
    }

    /// <summary>Whether the simulated cable is plugged in.</summary>
    public bool Present => _present;

    /// <summary>The device opened last, also after it was unplugged (tests look at when it closed).</summary>
    public SimulatedHidDevice? LastOpened => Volatile.Read(ref _last);

    /// <summary>Pulls the cable: the open device fails its next read as a real one does, and enumeration stops listing it.</summary>
    public void Unplug()
    {
        _present = false;
        Interlocked.Exchange(ref _open, null)?.Unplug();
    }

    /// <summary>Plugs the cable back in: the next scan finds the controller again.</summary>
    public void Plug() => _present = true;

    public IReadOnlyList<HidDeviceInfo> Enumerate() => _present ? [_info] : [];

    public IHidDevice Open(HidDeviceInfo info)
    {
        if (!_present) throw new HidException("The simulated controller is unplugged.");
        var device = new SimulatedHidDevice(_info, _log.Inputs);
        Volatile.Write(ref _open, device);
        Volatile.Write(ref _last, device);
        return device;
    }
}
