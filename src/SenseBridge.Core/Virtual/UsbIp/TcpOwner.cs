using System.Buffers.Binary;
using System.Net;
using System.Runtime.InteropServices;

namespace SenseBridge.Virtual.UsbIp;

/// <summary>
/// Which process owns the other end of a TCP connection on this PC (IPv4, <c>GetExtendedTcpTable</c>). For now only
/// logged, to learn on real PCs who connects to the USB/IP server: by the usbip-win2 sources a kernel work item opens
/// the socket, which would show as the System process (PID 4). Checking it comes later, once that is confirmed.
/// </summary>
public static partial class TcpOwner
{
    private const int AfInet = 2, TcpTableOwnerPidAll = 5;

    /// <summary>The owner of the connection from <paramref name="remote"/> to <paramref name="local"/>, or null when unknown.</summary>
    public static int? ProcessOf(IPEndPoint local, IPEndPoint remote)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var size = 0;
        GetExtendedTcpTable(0, ref size, false, AfInet, TcpTableOwnerPidAll, 0);
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedTcpTable(buffer, ref size, false, AfInet, TcpTableOwnerPidAll, 0) != 0) return null;
            var count = Marshal.ReadInt32(buffer);
            const int RowSize = 24; // state, local addr, local port, remote addr, remote port, pid
            for (var i = 0; i < count; i++)
            {
                var row = buffer + 4 + i * RowSize;
                // The client's row: its local end is our remote end, its remote end is our listening end.
                if (Address(row + 4).Equals(remote.Address) && Port(row + 8) == remote.Port
                    && Address(row + 12).Equals(local.Address) && Port(row + 16) == local.Port)
                    return Marshal.ReadInt32(row + 20);
            }
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static IPAddress Address(nint at) => new(BitConverter.GetBytes(Marshal.ReadInt32(at)));

    // The port sits in the low two bytes, in network order.
    private static int Port(nint at) => BinaryPrimitives.ReverseEndianness((ushort)Marshal.ReadInt32(at));

    [LibraryImport("iphlpapi.dll")]
    private static partial uint GetExtendedTcpTable(nint table, ref int size, [MarshalAs(UnmanagedType.Bool)] bool order, int family,
        int tableClass, uint reserved);
}
