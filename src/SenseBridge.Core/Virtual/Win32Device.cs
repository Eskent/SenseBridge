using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SenseBridge.Virtual;

/// <summary>Win32 plumbing for the driver clients (usbip-win2, HidHide): device interfaces, handles and IOCTLs.</summary>
internal static unsafe partial class Win32Device
{
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 1, FileShareWrite = 2;
    private const uint OpenExisting = 3;
    private const uint FileFlagOverlapped = 0x40000000;
    private const int ErrorIoPending = 997;
    private const uint CrSuccess = 0;
    private const uint CmGetDeviceInterfaceListPresent = 0;

    /// <summary>CTL_CODE from winioctl.h.</summary>
    public static uint CtlCode(uint deviceType, uint function, uint method, uint access) =>
        (deviceType << 16) | (access << 14) | (function << 2) | method;

    /// <summary>Paths of present device interfaces of one class.</summary>
    public static IReadOnlyList<string> InterfacePaths(Guid interfaceClass)
    {
        if (CM_Get_Device_Interface_List_SizeW(out var size, &interfaceClass, null, CmGetDeviceInterfaceListPresent) != CrSuccess ||
            size <= 1)
            return [];
        var buffer = new char[size];
        fixed (char* p = buffer)
        {
            if (CM_Get_Device_Interface_ListW(&interfaceClass, null, p, size, CmGetDeviceInterfaceListPresent) != CrSuccess)
                return [];
        }
        return new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>The device instance id behind an interface path (as HidHide's block list names devices).</summary>
    public static string? InstanceIdOfInterface(string interfacePath)
    {
        // DEVPKEY_Device_InstanceId (devpkey.h)
        var key = new DevPropKey { Fmtid = new Guid("78C34FC8-104A-4ACA-9EA4-524D52996E57"), Pid = 256 };
        var buffer = new char[512];
        var bytes = (uint)(buffer.Length * 2);
        fixed (char* path = interfacePath)
        fixed (char* p = buffer)
        {
            if (CM_Get_Device_Interface_PropertyW(path, &key, out _, (byte*)p, ref bytes, 0) != CrSuccess) return null;
        }
        return new string(buffer, 0, (int)(bytes / 2)).TrimEnd('\0');
    }

    /// <summary>"C:\x\y.exe" as "\Device\HarddiskVolume3\x\y.exe" (the form HidHide's allow list uses).</summary>
    public static string? DosDevicePath(string path)
    {
        if (path.Length < 3 || path[1] != ':') return null;
        var buffer = new char[512];
        uint n;
        fixed (char* drive = path[..2])
        fixed (char* p = buffer)
        {
            n = QueryDosDeviceW(drive, p, (uint)buffer.Length);
        }
        if (n == 0) return null;
        var device = new string(buffer).Split('\0')[0];
        return device + path[2..];
    }

    public static SafeFileHandle Open(string path, bool overlapped)
    {
        var h = CreateFileW(path, GenericRead | GenericWrite, FileShareRead | FileShareWrite, 0, OpenExisting,
            overlapped ? FileFlagOverlapped : 0, 0);
        if (h.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError(), $"Cannot open {path}");
        return h;
    }

    /// <summary>Synchronous IOCTL on a handle opened without overlapped I/O. Returns the bytes written to output.</summary>
    public static int Control(SafeFileHandle h, uint code, ReadOnlySpan<byte> input, Span<byte> output)
    {
        fixed (byte* pin = input)
        fixed (byte* pout = output)
        {
            if (!DeviceIoControl(h, code, pin, (uint)input.Length, pout, (uint)output.Length, out var returned, null))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            return (int)returned;
        }
    }

    /// <summary>
    /// IOCTL on an overlapped handle, waiting at most <paramref name="timeoutMs"/>; on timeout it is cancelled and
    /// <see cref="TimeoutException"/> is thrown. The buffers stay pinned until the driver is done with them.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static int Control(SafeFileHandle h, uint code, byte[] input, byte[] output, int timeoutMs)
    {
        using var bound = ThreadPoolBoundHandle.BindHandle(h);
        using var done = new ManualResetEventSlim();
        uint error = 0, transferred = 0;
        var ov = bound.AllocateNativeOverlapped((e, n, _) =>
        {
            error = e;
            transferred = n;
            done.Set();
        }, null, new object[] { input, output });
        try
        {
            fixed (byte* pin = input)
            fixed (byte* pout = output)
            {
                if (!DeviceIoControl(h, code, pin, (uint)input.Length, pout, (uint)output.Length, out _, ov))
                {
                    var e = Marshal.GetLastPInvokeError();
                    if (e != ErrorIoPending) throw new Win32Exception(e);
                }
            }
            if (!done.Wait(timeoutMs))
            {
                CancelIoEx(h, ov);
                done.Wait();
                throw new TimeoutException($"The driver did not answer within {timeoutMs / 1000} s.");
            }
            if (error != 0) throw new Win32Exception((int)error);
            return (int)transferred;
        }
        finally
        {
            bound.FreeNativeOverlapped(ov);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DevPropKey
    {
        public Guid Fmtid;
        public uint Pid;
    }

    [LibraryImport("CfgMgr32.dll")]
    private static partial uint CM_Get_Device_Interface_List_SizeW(out uint size, Guid* interfaceClass, char* deviceId, uint flags);

    [LibraryImport("CfgMgr32.dll")]
    private static partial uint CM_Get_Device_Interface_ListW(Guid* interfaceClass, char* deviceId, char* buffer, uint size, uint flags);

    [LibraryImport("CfgMgr32.dll")]
    private static partial uint CM_Get_Device_Interface_PropertyW(char* interfacePath, DevPropKey* key, out uint type, byte* buffer,
        ref uint size, uint flags);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint QueryDosDeviceW(char* deviceName, char* targetPath, uint max);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint creation,
        uint flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(SafeFileHandle device, uint code, void* inBuffer, uint inSize, void* outBuffer,
        uint outSize, out uint returned, NativeOverlapped* overlapped);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CancelIoEx(SafeFileHandle file, NativeOverlapped* overlapped);
}
