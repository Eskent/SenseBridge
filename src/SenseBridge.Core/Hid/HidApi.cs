using System.Runtime.InteropServices;
using System.Text;

namespace SenseBridge.Hid;

/// <summary>hidapi wrapper: enumeration and opening. Thread-safe for enumeration (serialized).</summary>
public static unsafe class HidApi
{
    private static readonly Lock InitLock = new();
    private static bool _initialized;

    public static string Version
    {
        get
        {
            EnsureInit();
            return Marshal.PtrToStringUTF8((nint)HidApiNative.VersionStr()) ?? "?";
        }
    }

    public static void EnsureInit()
    {
        lock (InitLock)
        {
            if (_initialized) return;
            if (HidApiNative.Init() != 0)
                throw new HidException("hid_init failed");
            _initialized = true;
        }
    }

    public static IReadOnlyList<HidDeviceInfo> Enumerate(ushort vendorId, ushort productId = 0)
    {
        EnsureInit();
        var result = new List<HidDeviceInfo>();
        lock (InitLock)
        {
            var head = HidApiNative.Enumerate(vendorId, productId);
            try
            {
                for (var p = head; p != null; p = p->Next)
                {
                    result.Add(new HidDeviceInfo(
                        Marshal.PtrToStringUTF8((nint)p->Path) ?? "",
                        p->VendorId,
                        p->ProductId,
                        Str(p->SerialNumber),
                        Str(p->ManufacturerString),
                        Str(p->ProductString),
                        p->UsagePage,
                        p->Usage,
                        p->InterfaceNumber,
                        (HidBusType)p->BusType));
                }
            }
            finally
            {
                if (head != null) HidApiNative.FreeEnumeration(head);
            }
        }
        return result;
    }

    /// <summary>Writes wait at most this long, so a stuck controller never holds up its session's exit (USB / Bluetooth).</summary>
    private const uint UsbWriteTimeoutMs = 150, BluetoothWriteTimeoutMs = 500;

    public static IHidDevice Open(HidDeviceInfo info)
    {
        EnsureInit();
        var pathBytes = Encoding.UTF8.GetBytes(info.Path + "\0");
        HidDeviceHandle handle;
        fixed (byte* p = pathBytes) handle = HidApiNative.OpenPath(p);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            throw new HidException($"Cannot open device (busy or access denied): {LastError(0)}");
        }
        if (OperatingSystem.IsWindows())
        {
            try
            {
                HidApiNative.SetWriteTimeout(handle, info.BusType == HidBusType.Bluetooth ? BluetoothWriteTimeoutMs : UsbWriteTimeoutMs);
            }
            catch (EntryPointNotFoundException)
            {
                // An hidapi older than 0.15: writes keep its own 1 s limit.
            }
        }
        return new HidApiDevice(handle, info);
    }

    internal static string LastError(nint dev)
    {
        var e = HidApiNative.Error(dev);
        return e == null ? "unknown error" : new string(e);
    }

    internal static string LastError(HidDeviceHandle dev)
    {
        var e = HidApiNative.ErrorOf(dev);
        return e == null ? "unknown error" : new string(e);
    }

    private static string? Str(char* s) => s == null ? null : new string(s);
}

/// <summary>
/// One open device. Calls on a disposed device throw <see cref="ObjectDisposedException"/>; a call already running
/// keeps the handle open until it returns (<see cref="HidDeviceHandle"/>).
/// </summary>
internal sealed unsafe class HidApiDevice(HidDeviceHandle handle, HidDeviceInfo info) : IHidDevice
{
    public HidDeviceInfo Info { get; } = info;

    public int Read(Span<byte> buffer, int timeoutMs)
    {
        int n;
        fixed (byte* p = buffer) n = HidApiNative.ReadTimeout(handle, p, (nuint)buffer.Length, timeoutMs);
        if (n < 0) throw new HidException($"Read failed: {HidApi.LastError(handle)}");
        return n;
    }

    public void Write(ReadOnlySpan<byte> report)
    {
        int n;
        fixed (byte* p = report) n = HidApiNative.Write(handle, p, (nuint)report.Length);
        if (n < 0) throw new HidException($"Write failed: {HidApi.LastError(handle)}");
    }

    public int GetFeature(Span<byte> buffer)
    {
        int n;
        fixed (byte* p = buffer) n = HidApiNative.GetFeatureReport(handle, p, (nuint)buffer.Length);
        if (n < 0) throw new HidException($"Feature 0x{buffer[0]:X2} failed: {HidApi.LastError(handle)}");
        return n;
    }

    public void Dispose() => handle.Dispose();
}
