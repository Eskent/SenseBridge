using System.Runtime.InteropServices;

namespace SenseBridge.Hid;

/// <summary>P/Invoke bindings for hidapi 0.16 (native/win-x64/hidapi.dll). Signatures follow hidapi.h.</summary>
internal static unsafe partial class HidApiNative
{
    private const string Lib = "hidapi";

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
    public static partial nint OpenPath(byte* path);

    [LibraryImport(Lib, EntryPoint = "hid_close")]
    public static partial void Close(nint dev);

    [LibraryImport(Lib, EntryPoint = "hid_write")]
    public static partial int Write(nint dev, byte* data, nuint length);

    [LibraryImport(Lib, EntryPoint = "hid_read_timeout")]
    public static partial int ReadTimeout(nint dev, byte* data, nuint length, int milliseconds);

    [LibraryImport(Lib, EntryPoint = "hid_get_feature_report")]
    public static partial int GetFeatureReport(nint dev, byte* data, nuint length);

    [LibraryImport(Lib, EntryPoint = "hid_send_feature_report")]
    public static partial int SendFeatureReport(nint dev, byte* data, nuint length);

    [LibraryImport(Lib, EntryPoint = "hid_error")]
    public static partial char* Error(nint dev);

    [LibraryImport(Lib, EntryPoint = "hid_version_str")]
    public static partial byte* VersionStr();
}
