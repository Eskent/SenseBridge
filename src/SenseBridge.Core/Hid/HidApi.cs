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

    public static IHidDevice Open(HidDeviceInfo info)
    {
        EnsureInit();
        var pathBytes = Encoding.UTF8.GetBytes(info.Path + "\0");
        nint handle;
        fixed (byte* p = pathBytes) handle = HidApiNative.OpenPath(p);
        if (handle == 0)
            throw new HidException($"Cannot open device (busy or access denied): {LastError(0)}");
        return new HidApiDevice(handle, info);
    }

    internal static string LastError(nint dev)
    {
        var e = HidApiNative.Error(dev);
        return e == null ? "unknown error" : new string(e);
    }

    private static string? Str(char* s) => s == null ? null : new string(s);
}

internal sealed unsafe class HidApiDevice(nint handle, HidDeviceInfo info) : IHidDevice
{
    private nint _handle = handle;

    public HidDeviceInfo Info { get; } = info;

    public int Read(Span<byte> buffer, int timeoutMs)
    {
        int n;
        fixed (byte* p = buffer) n = HidApiNative.ReadTimeout(Handle, p, (nuint)buffer.Length, timeoutMs);
        if (n < 0) throw new HidException($"Read failed: {HidApi.LastError(Handle)}");
        return n;
    }

    public void Write(ReadOnlySpan<byte> report)
    {
        int n;
        fixed (byte* p = report) n = HidApiNative.Write(Handle, p, (nuint)report.Length);
        if (n < 0) throw new HidException($"Write failed: {HidApi.LastError(Handle)}");
    }

    public int GetFeature(Span<byte> buffer)
    {
        int n;
        fixed (byte* p = buffer) n = HidApiNative.GetFeatureReport(Handle, p, (nuint)buffer.Length);
        if (n < 0) throw new HidException($"Feature 0x{buffer[0]:X2} failed: {HidApi.LastError(Handle)}");
        return n;
    }

    private nint Handle => _handle != 0 ? _handle : throw new ObjectDisposedException(nameof(HidApiDevice));

    public void Dispose()
    {
        var h = Interlocked.Exchange(ref _handle, 0);
        if (h != 0) HidApiNative.Close(h);
    }
}
