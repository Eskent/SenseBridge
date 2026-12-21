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

/// <summary>One virtual controller that replays a session log in real time, in a loop (SPEC §4.4, demo mode).</summary>
public sealed class SimulatedDeviceSource : IDeviceSource
{
    private readonly SessionLog _log;
    private readonly HidDeviceInfo _info;

    public SimulatedDeviceSource(string sessionLogPath)
    {
        _log = SessionLog.Load(sessionLogPath);
        var pid = _log.Kind switch
        {
            ControllerKind.DualSenseEdge => SonyIds.DualSenseEdge,
            ControllerKind.DualShock4 => SonyIds.DualShock4V2,
            _ => SonyIds.DualSense,
        };
        _info = new HidDeviceInfo($"sim://{System.IO.Path.GetFileName(sessionLogPath)}", SonyIds.Vendor, pid,
            "SIMULATED", "SenseBridge", "Simulated controller", 1, 5, -1,
            _log.Transport == Transport.Bluetooth ? HidBusType.Bluetooth : HidBusType.Usb);
    }

    public IReadOnlyList<HidDeviceInfo> Enumerate() => [_info];

    public IHidDevice Open(HidDeviceInfo info) => new SimulatedHidDevice(_info, _log.Inputs);
}
