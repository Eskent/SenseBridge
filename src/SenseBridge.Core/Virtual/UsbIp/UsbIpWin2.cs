using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;

namespace SenseBridge.Virtual.UsbIp;

/// <summary>What the installed usbip-win2 allows.</summary>
public enum UsbIpWin2State
{
    NotInstalled,
    /// <summary>A release known to be unsafe (0.9.7.8 corrupts kernel memory, per its author).</summary>
    Refused,
    /// <summary>A release whose request layout SenseBridge does not know.</summary>
    UnknownRelease,
    Ready,
}

/// <summary>
/// The usbip-win2 driver's public interface (<c>refs/usbip-win2/include/usbip/vhci.h</c>, BSD-2-Clause, facts only):
/// asks it to connect to our USB/IP server and attach the device once (<c>PLUGIN_HARDWARE_ONCE</c>), or to unplug it.
/// No administrator rights are needed: the driver's device grants read and write to everyone (<c>vhci.cpp</c>).
/// </summary>
public static class UsbIpWin2
{
    /// <summary>GUID_DEVINTERFACE_USBIP_VHCI.</summary>
    public static readonly Guid InterfaceGuid = new("B4030C06-DC5F-4FCC-87EB-E5515A0935C0");

    private const int AttachTimeoutMs = 10_000;

    // CTL_CODE(FILE_DEVICE_UNKNOWN, function, METHOD_BUFFERED, FILE_READ_DATA | FILE_WRITE_DATA)
    private static readonly uint PlugoutHardware = Win32Device.CtlCode(0x22, 0x801, 0, 3);
    private static readonly uint PluginHardwareOnce = Win32Device.CtlCode(0x22, 0x806, 0, 3);

    /// <summary>
    /// <c>vhci::ioctl::plugin_hardware</c> by release: total size (the driver rejects any other before it connects)
    /// and where <c>busid[32]</c> starts; <c>service[32]</c> and <c>host[1025]</c> follow it. 0.9.7.x: size, port,
    /// strings (1100; 0.9.7.8 adds serial[16]). 0.9.8.0 adds <c>wsk_events</c> (1120). 0.9.8.1 inserts
    /// <c>location_hash</c> after <c>port</c> (1124, as DSZ records). A release goes into this table only once it is
    /// published and checked on hardware: any other is refused before anything is sent (UnknownRelease). The next one
    /// changes the layout again (vhci.h on master: 1118, padded to 1120), and its Security Note may bring new limits
    /// (RISKS.md #13).
    /// </summary>
    internal static (int Size, int BusId)? Layout(Version v) => (v.Major, v.Minor, v.Build, v.Revision) switch
    {
        (0, 9, 7, 8) => null,
        (0, 9, 7, _) => (1100, 8),
        (0, 9, 8, 0) => (1120, 8),
        (0, 9, 8, 1) => (1124, 12),
        _ => null,
    };

    /// <summary>The installed release, from <c>%ProgramFiles%\USBip\usbip.exe</c> (the official installer's place).</summary>
    public static Version? InstalledVersion()
    {
        var exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "USBip", "usbip.exe");
        if (!File.Exists(exe)) return null;
        var info = FileVersionInfo.GetVersionInfo(exe);
        return new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart);
    }

    public static UsbIpWin2State State(out Version? version)
    {
        version = InstalledVersion();
        if (!OperatingSystem.IsWindows() || version is null || Win32Device.InterfacePaths(InterfaceGuid).Count == 0)
            return UsbIpWin2State.NotInstalled;
        if (version == new Version(0, 9, 7, 8)) return UsbIpWin2State.Refused;
        return Layout(version) is null ? UsbIpWin2State.UnknownRelease : UsbIpWin2State.Ready;
    }

    /// <summary>Builds the plug-in request for one layout. The answer (the port) comes back at offset 4.</summary>
    internal static byte[] PluginRequest((int Size, int BusId) layout, string busId, int serverPort)
    {
        var req = new byte[layout.Size];
        BinaryPrimitives.WriteUInt32LittleEndian(req, (uint)layout.Size);
        Put(req.AsSpan(layout.BusId, 32), busId);
        Put(req.AsSpan(layout.BusId + 32, 32), serverPort.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Put(req.AsSpan(layout.BusId + 64, 1025), "127.0.0.1");
        return req;

        static void Put(Span<byte> field, string s) =>
            Encoding.ASCII.GetBytes(s.AsSpan(0, Math.Min(s.Length, field.Length - 1)), field);
    }

    /// <summary>
    /// Asks the driver to connect to our server on <paramref name="serverPort"/> and attach <paramref name="busId"/>.
    /// Returns the driver's port number (for <see cref="Detach"/>). The server must already be listening.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static int Attach(string busId, int serverPort)
    {
        if (State(out var version) != UsbIpWin2State.Ready)
            throw new InvalidOperationException($"usbip-win2 {version?.ToString() ?? "is not installed"} cannot be used.");
        var layout = Layout(version!)!.Value;
        var path = Win32Device.InterfacePaths(InterfaceGuid)[0];
        using var h = Win32Device.Open(path, overlapped: true);
        var request = PluginRequest(layout, busId, serverPort);
        var answer = new byte[layout.Size];
        Win32Device.Control(h, PluginHardwareOnce, request, answer, AttachTimeoutMs);
        var port = BinaryPrimitives.ReadInt32LittleEndian(answer.AsSpan(4));
        if (port <= 0) throw new InvalidOperationException("usbip-win2 attached the device to no port.");
        return port;
    }

    /// <summary>Unplugs the device on <paramref name="port"/>. Closing our server also detaches it.</summary>
    public static void Detach(int port)
    {
        var paths = Win32Device.InterfacePaths(InterfaceGuid);
        if (paths.Count == 0) return;
        using var h = Win32Device.Open(paths[0], overlapped: false);
        Span<byte> req = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(req, 8);
        BinaryPrimitives.WriteInt32LittleEndian(req[4..], port);
        Win32Device.Control(h, PlugoutHardware, req, []);
    }
}
