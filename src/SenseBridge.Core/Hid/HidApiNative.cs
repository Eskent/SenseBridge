using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SenseBridge.Hid;

/// <summary>
/// A <c>hid_device*</c>. The marshaller counts every call that passes it, so <c>hid_close</c> runs only after the last
/// one has returned, even when another thread disposes the device during a read or a feature request.
/// </summary>
internal sealed class HidDeviceHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public HidDeviceHandle()
        : base(ownsHandle: true)
    {
    }

    protected override bool ReleaseHandle()
    {
        HidApiNative.Close(handle);
        return true;
    }
}

/// <summary>P/Invoke bindings for hidapi 0.16 (native/win-x64/hidapi.dll). Signatures follow hidapi.h.</summary>
internal static unsafe partial class HidApiNative
{
    private const string Lib = "hidapi";

    /// <summary>
    /// hidapi.dll is loaded from SenseBridge's own folder by its full path, never found through PATH or the current
    /// folder: a copy planted there would run inside SenseBridge (the other native libraries come from System32).
    /// </summary>
    static HidApiNative() => NativeLibrary.SetDllImportResolver(typeof(HidApiNative).Assembly, Resolve);

    private static nint Resolve(string name, System.Reflection.Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (name != Lib || !OperatingSystem.IsWindows()) return 0;
        var path = Path.Combine(AppContext.BaseDirectory, Lib + ".dll");
        return File.Exists(path) ? NativeLibrary.Load(path) : 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct HidDeviceInfoNative
    {
        public byte* Path;
        public ushort VendorId;
        public ushort ProductId;
        public char* SerialNumber; // wchar_t* (UTF-16 on Windows)
        public ushort ReleaseNumber;
        public char* ManufacturerString;
        public char* ProductString;
        public ushort UsagePage;
        public ushort Usage;
        public int InterfaceNumber;
        public HidDeviceInfoNative* Next;
        public int BusType; // hid_bus_type
    }

    [LibraryImport(Lib, EntryPoint = "hid_init")]
    public static partial int Init();

    [LibraryImport(Lib, EntryPoint = "hid_exit")]
    public static partial int Exit();

    [LibraryImport(Lib, EntryPoint = "hid_enumerate")]
    public static partial HidDeviceInfoNative* Enumerate(ushort vendorId, ushort productId);

    [LibraryImport(Lib, EntryPoint = "hid_free_enumeration")]
    public static partial void FreeEnumeration(HidDeviceInfoNative* devs);

    [LibraryImport(Lib, EntryPoint = "hid_open_path")]
    public static partial HidDeviceHandle OpenPath(byte* path);

    [LibraryImport(Lib, EntryPoint = "hid_close")]
    public static partial void Close(nint dev);

    [LibraryImport(Lib, EntryPoint = "hid_write")]
    public static partial int Write(HidDeviceHandle dev, byte* data, nuint length);

    [LibraryImport(Lib, EntryPoint = "hid_read_timeout")]
    public static partial int ReadTimeout(HidDeviceHandle dev, byte* data, nuint length, int milliseconds);

    [LibraryImport(Lib, EntryPoint = "hid_get_feature_report")]
    public static partial int GetFeatureReport(HidDeviceHandle dev, byte* data, nuint length);

    [LibraryImport(Lib, EntryPoint = "hid_send_feature_report")]
    public static partial int SendFeatureReport(HidDeviceHandle dev, byte* data, nuint length);

    /// <summary>Windows only (hidapi 0.15+): how long <c>hid_write</c> waits; 1000 ms by default.</summary>
    [LibraryImport(Lib, EntryPoint = "hid_winapi_set_write_timeout")]
    public static partial void SetWriteTimeout(HidDeviceHandle dev, uint milliseconds);

    /// <summary>The last error of hidapi itself (open, enumerate): <c>hid_error(NULL)</c>.</summary>
    [LibraryImport(Lib, EntryPoint = "hid_error")]
    public static partial char* Error(nint dev);

    [LibraryImport(Lib, EntryPoint = "hid_error")]
    public static partial char* ErrorOf(HidDeviceHandle dev);

    [LibraryImport(Lib, EntryPoint = "hid_version_str")]
    public static partial byte* VersionStr();
}
