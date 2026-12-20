using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using SenseBridge.Hid;

namespace SenseBridge.Diagnostics;

public enum BluetoothVerdict
{
    /// <summary>At least one PC Bluetooth radio, version 4.2 or newer.</summary>
    Ok,

    /// <summary>A radio exists but reports a version older than 4.2 (works, but expect stutter with haptics).</summary>
    Old,

    /// <summary>No PC Bluetooth radio at all.</summary>
    NoRadio,
}

public sealed record BluetoothRadio(string Name, ushort ManufacturerId, string Manufacturer, int? HciVersion, int? LmpVersion,
    ushort LmpSubversion)
{
    public string VersionText => BluetoothCheck.VersionName(LmpVersion ?? HciVersion);
}

/// <summary>A USB dongle that pairs the controller itself and hides it from Windows (SPEC §4.1).</summary>
public sealed record GamingAdapter(string Vendor, ushort VendorId, ushort ProductId, string? Product);

public sealed record BluetoothReport(BluetoothVerdict Verdict, IReadOnlyList<BluetoothRadio> Radios,
    IReadOnlyList<GamingAdapter> GamingAdapters, int ControllersOnBluetooth)
{
    public string ToText()
    {
        var sb = new StringBuilder();
        var c = CultureInfo.InvariantCulture;
        sb.AppendLine(c, $"Verdict: {Verdict}");
        if (Radios.Count == 0) sb.AppendLine("PC Bluetooth radios: none");
        foreach (var r in Radios)
        {
            sb.AppendLine(c, $"Radio: {r.Name} · {r.Manufacturer} (id {r.ManufacturerId}) · Bluetooth {r.VersionText} " +
                             $"(HCI {r.HciVersion?.ToString(c) ?? "?"}, LMP {r.LmpVersion?.ToString(c) ?? "?"}, subversion 0x{r.LmpSubversion:X4})");
        }
        foreach (var g in GamingAdapters)
            sb.AppendLine(c, $"Gaming adapter: {g.Vendor} {g.Product} (VID {g.VendorId:X4} PID {g.ProductId:X4}) — pairs the controller itself; Windows does not see a DualSense through it");
        sb.AppendLine(c, $"Sony controllers connected over Bluetooth: {ControllersOnBluetooth}");
        return sb.ToString();
    }
}

/// <summary>
/// Checks whether this PC can talk to a DualSense over Bluetooth directly (SPEC §4.1, §11).
/// Struct layouts and the IOCTL code are taken from the Windows SDK 10.0.26100 headers
/// (bluetoothapis.h, bthdef.h, bthioctl.h); natural alignment, no #pragma pack.
/// </summary>
public static partial class BluetoothCheck
{
    // Known vendors of controller dongles that hide the controller from Windows. Each entry must be verified.
    private static readonly Dictionary<ushort, string> GamingAdapterVendors = new()
    {
        [0x2DC8] = "8BitDo", // verified 2026-12-19: USB\VID_2DC8&PID_6013 on the dev PC
    };

    // Bluetooth SIG company identifiers (BTH_MFG_* in bthdef.h, plus SIG assigned numbers).
    private static readonly Dictionary<ushort, string> Manufacturers = new()
    {
        [2] = "Intel",
        [10] = "Qualcomm (CSR)",
        [15] = "Broadcom",
        [29] = "Qualcomm",
        [70] = "MediaTek",
        [72] = "Marvell",
        [93] = "Realtek",
        [69] = "Atheros",
    };

    public static string VersionName(int? v) => v switch
    {
        null => "unknown",
        0 => "1.0b",
        1 => "1.1",
        2 => "1.2",
        3 => "2.0",
        4 => "2.1",
        5 => "3.0",
        6 => "4.0",
        7 => "4.1",
        8 => "4.2",
        9 => "5.0",
        10 => "5.1",
        11 => "5.2",
        12 => "5.3",
        13 => "5.4",
        14 => "6.0",
        _ => $"newer than 6.0 ({v})",
    };

    public static BluetoothReport Run()
    {
        var radios = FindRadios();
        var adapters = new List<GamingAdapter>();
        var controllersOnBt = 0;
        try
        {
            foreach (var d in HidApi.Enumerate(0))
            {
                if (GamingAdapterVendors.TryGetValue(d.VendorId, out var vendor) &&
                    !adapters.Any(a => a.VendorId == d.VendorId && a.ProductId == d.ProductId))
                    adapters.Add(new GamingAdapter(vendor, d.VendorId, d.ProductId, d.Product));
                if (d.VendorId == Protocol.SonyIds.Vendor && d.BusType == HidBusType.Bluetooth) controllersOnBt++;
            }
        }
        catch (Exception ex) when (ex is HidException or DllNotFoundException)
        {
            Serilog.Log.Warning(ex, "Bluetooth check: HID enumeration failed");
        }

        var verdict = radios.Count == 0 ? BluetoothVerdict.NoRadio
            : radios.Any(r => (r.LmpVersion ?? r.HciVersion ?? 99) >= 8) ? BluetoothVerdict.Ok
            : BluetoothVerdict.Old;
        return new BluetoothReport(verdict, radios, adapters, controllersOnBt);
    }

    private static unsafe List<BluetoothRadio> FindRadios()
    {
        var result = new List<BluetoothRadio>();
        var findParams = new BluetoothFindRadioParams { DwSize = (uint)sizeof(BluetoothFindRadioParams) };
        nint find;
        nint radio;
        try
        {
            find = BluetoothFindFirstRadio(ref findParams, out radio);
        }
        catch (DllNotFoundException)
        {
            return result; // Bluetooth stack not installed at all
        }
        if (find == 0) return result;

        try
        {
            do
            {
                try
                {
                    result.Add(Describe(radio));
                }
                finally
                {
                    CloseHandle(radio);
                }
            } while (BluetoothFindNextRadio(find, out radio));
        }
        finally
        {
            BluetoothFindRadioClose(find);
        }
        return result;
    }

    private static unsafe BluetoothRadio Describe(nint radio)
    {
        var info = new BluetoothRadioInfo { DwSize = (uint)sizeof(BluetoothRadioInfo) };
        var name = "Bluetooth radio";
        ushort mfg = 0, sub = 0;
        if (BluetoothGetRadioInfo(radio, ref info) == 0)
        {
            name = new string(info.Name, 0, 248).TrimEnd('\0');
            mfg = info.Manufacturer;
            sub = info.LmpSubversion;
        }

        int? hci = null, lmp = null;
        var local = new BthLocalRadioInfo();
        if (DeviceIoControl(radio, IoctlBthGetLocalInfo, null, 0, &local, (uint)sizeof(BthLocalRadioInfo), out _, 0))
        {
            hci = local.HciVersion;
            lmp = local.LmpVersion;
            if (mfg == 0) mfg = local.Mfg;
        }

        return new BluetoothRadio(name, mfg, Manufacturers.GetValueOrDefault(mfg, "unknown vendor"), hci, lmp, sub);
    }

    // CTL_CODE(FILE_DEVICE_BLUETOOTH = 0x41, 0, METHOD_BUFFERED, FILE_ANY_ACCESS) — bthioctl.h IOCTL_BTH_GET_LOCAL_INFO
    private const uint IoctlBthGetLocalInfo = 0x41 << 16;

    [StructLayout(LayoutKind.Sequential)]
    private struct BluetoothFindRadioParams
    {
        public uint DwSize;
    }

    // BLUETOOTH_RADIO_INFO (bluetoothapis.h): DWORD, BLUETOOTH_ADDRESS (8, aligned 8), WCHAR[248], ULONG, USHORT, USHORT.
    [StructLayout(LayoutKind.Explicit, Size = 520)]
    private unsafe struct BluetoothRadioInfo
    {
        [FieldOffset(0)] public uint DwSize;
        [FieldOffset(8)] public ulong Address;
        [FieldOffset(16)] public fixed char Name[248];
        [FieldOffset(512)] public uint ClassOfDevice;
        [FieldOffset(516)] public ushort LmpSubversion;
        [FieldOffset(518)] public ushort Manufacturer;
    }

    // BTH_LOCAL_RADIO_INFO (bthioctl.h): BTH_DEVICE_INFO localInfo (272 = ULONG, pad, BTH_ADDR, BTH_COD, CHAR[248], pad),
    // ULONG flags @272, USHORT hciRevision @276, UCHAR hciVersion @278, BTH_RADIO_INFO @280
    // (ULONGLONG lmpSupportedFeatures, USHORT mfg @288, USHORT lmpSubversion @290, UCHAR lmpVersion @292).
    [StructLayout(LayoutKind.Explicit, Size = 296)]
    private struct BthLocalRadioInfo
    {
        [FieldOffset(272)] public uint Flags;
        [FieldOffset(276)] public ushort HciRevision;
        [FieldOffset(278)] public byte HciVersion;
        [FieldOffset(288)] public ushort Mfg;
        [FieldOffset(290)] public ushort LmpSubversion;
        [FieldOffset(292)] public byte LmpVersion;
    }

    [LibraryImport("BluetoothApis.dll")]
    private static partial nint BluetoothFindFirstRadio(ref BluetoothFindRadioParams p, out nint radio);

    [LibraryImport("BluetoothApis.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool BluetoothFindNextRadio(nint find, out nint radio);

    [LibraryImport("BluetoothApis.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool BluetoothFindRadioClose(nint find);

    [LibraryImport("BluetoothApis.dll")]
    private static partial uint BluetoothGetRadioInfo(nint radio, ref BluetoothRadioInfo info);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool DeviceIoControl(nint device, uint code, void* inBuffer, uint inSize,
        void* outBuffer, uint outSize, out uint returned, nint overlapped);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);
}
