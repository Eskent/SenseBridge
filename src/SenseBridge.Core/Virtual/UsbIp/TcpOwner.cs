using System.Buffers.Binary;
using System.Net;
using System.Runtime.InteropServices;

namespace SenseBridge.Virtual.UsbIp;

/// <summary>
/// Which process owns the other end of a TCP connection on this PC (IPv4, <c>GetExtendedTcpTable</c>). The USB/IP server
/// answers only the usbip-win2 driver, whose kernel work item opens the socket: the System process (PID 4, measured).
/// </summary>
public static partial class TcpOwner
{
    private const int AfInet = 2, TcpTableOwnerPidAll = 5, ErrorInsufficientBuffer = 122;
    private const int RowSize = 24; // state, local addr, local port, remote addr, remote port, pid

    /// <summary>The owner of the connection from <paramref name="remote"/> to <paramref name="local"/>, or null when unknown.</summary>
    public static int? ProcessOf(IPEndPoint local, IPEndPoint remote)
    {
        if (!OperatingSystem.IsWindows()) return null;
        // Other programs open connections all the time: a table that grew between sizing and reading is read again.
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var size = 0;
            GetExtendedTcpTable(0, ref size, false, AfInet, TcpTableOwnerPidAll, 0);
            size += 32 * RowSize;
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                var result = GetExtendedTcpTable(buffer, ref size, false, AfInet, TcpTableOwnerPidAll, 0);
                if (result == ErrorInsufficientBuffer) continue;
                if (result != 0) return null;
                var count = Marshal.ReadInt32(buffer);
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
        return null;
    }

    private static IPAddress Address(nint at) => new(BitConverter.GetBytes(Marshal.ReadInt32(at)));

    // The port sits in the low two bytes, in network order.
    private static int Port(nint at) => BinaryPrimitives.ReverseEndianness((ushort)Marshal.ReadInt32(at));

    [LibraryImport("iphlpapi.dll")]
    private static partial uint GetExtendedTcpTable(nint table, ref int size, [MarshalAs(UnmanagedType.Bool)] bool order, int family,
        int tableClass, uint reserved);
}
