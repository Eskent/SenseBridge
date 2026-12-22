using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Serilog;

namespace SenseBridge.Audio;

public enum AudioFlow
{
    Render = 0,
    Capture = 1,
}

public enum AudioRole
{
    Console = 0,
    Multimedia = 1,
    Communications = 2,
}

/// <summary>A Windows sound device: its endpoint id, its name, and the USB device it belongs to (if any).</summary>
public sealed record AudioEndpoint(string Id, string Name, AudioFlow Flow, string? UsbInstanceId);

/// <summary>
/// Windows sound devices through the Core Audio API (MMDevice): list them, find which USB device each belongs to,
/// read and set the default ones. Setting a default uses <c>IPolicyConfig</c>, the interface Windows' own Sound settings
/// use; SenseBridge only ever puts back a default that plugging in a virtual controller took away.
/// </summary>
[SupportedOSPlatform("windows")]
public static partial class AudioEndpoints
{
    private const uint DeviceStateActive = 0x1;
    private const uint StgmRead = 0;
    private static readonly PropertyKey FriendlyName = new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 14);
    private static readonly PropertyKey InstanceIdKey = new(new Guid("78c34fc8-104a-4aca-9ea4-524d52996e57"), 256);

    /// <summary>Active sound devices of one direction.</summary>
    public static IReadOnlyList<AudioEndpoint> List(AudioFlow flow)
    {
        var result = new List<AudioEndpoint>();
        var enumerator = Enumerator();
        IMMDeviceCollection? collection = null;
        try
        {
            if (enumerator.EnumAudioEndpoints(flow, DeviceStateActive, out collection) != 0) return result;
            collection.GetCount(out var count);
            for (uint i = 0; i < count; i++)
            {
                if (collection.Item(i, out var device) != 0) continue;
                try
                {
                    if (Describe(device, flow) is { } endpoint) result.Add(endpoint);
                }
                finally
                {
                    Release(device);
                }
            }
            return result;
        }
        finally
        {
            Release(collection);
            Release(enumerator);
        }
    }

    /// <summary>
    /// The sound device of the wired controller behind a HID path (its HID and sound functions share one USB device),
    /// or null: Bluetooth, a recording, a controller without sound, or Windows has not set it up yet.
    /// </summary>
    public static AudioEndpoint? OfController(string hidPath, AudioFlow flow)
    {
        if (Virtual.Win32Device.InstanceIdOfInterface(hidPath) is not { } instance) return null;
        if (UsbParent(instance) is not { } usb) return null;
        foreach (var endpoint in List(flow))
            if (string.Equals(endpoint.UsbInstanceId, usb, StringComparison.OrdinalIgnoreCase)) return endpoint;
        return null;
    }

    /// <summary>The default device's id for a direction and role, or null when there is none.</summary>
    public static string? DefaultId(AudioFlow flow, AudioRole role)
    {
        var enumerator = Enumerator();
        IMMDevice? device = null;
        try
        {
            if (enumerator.GetDefaultAudioEndpoint(flow, role, out device) != 0) return null;
            return device.GetId(out var id) == 0 ? id : null;
        }
        finally
        {
            Release(device);
            Release(enumerator);
        }
    }

    /// <summary>Makes a device the default for a role, as Windows' Sound settings do.</summary>
    public static bool SetDefault(string id, AudioRole role)
    {
        try
        {
            var policy = (IPolicyConfig)new PolicyConfigClient();
            return policy.SetDefaultEndpoint(id, role) == 0;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException)
        {
            Log.Warning(ex, "The default sound device could not be set");
            return false;
        }
    }

    /// <summary>The device's id, name and owning USB device; null if it cannot be read.</summary>
    private static AudioEndpoint? Describe(IMMDevice device, AudioFlow flow)
    {
        if (device.GetId(out var id) != 0) return null;
        string name = id, instance = "";
        if (device.OpenPropertyStore(StgmRead, out var store) == 0)
        {
            try
            {
                name = ReadString(store, FriendlyName) ?? id;
                instance = ReadString(store, InstanceIdKey) ?? "";
            }
            finally
            {
                Release(store);
            }
        }
        // Endpoint devnodes are "SWD\MMDEVAPI\" + the endpoint id; their parent is the USB audio function.
        if (instance.Length == 0) instance = @"SWD\MMDEVAPI\" + id;
        return new AudioEndpoint(id, name, flow, UsbParent(instance));
    }

    private static string? ReadString(IPropertyStore store, PropertyKey key)
    {
        if (store.GetValue(ref key, out var value) != 0) return null;
        try
        {
            return value.Type == 31 /* VT_LPWSTR */ ? Marshal.PtrToStringUni(value.Pointer) : null;
        }
        finally
        {
            PropVariantClear(ref value);
        }
    }

    /// <summary>
    /// The first USB device above a device in the tree: endpoint → audio function → USB device, or HID collection →
    /// HID function → the same USB device.
    /// </summary>
    private static unsafe string? UsbParent(string instance)
    {
        if (instance.Length == 0) return null;
        var buffer = stackalloc char[512];
        fixed (char* p = instance)
        {
            if (CM_Locate_DevNodeW(out var node, p, 0) != 0) return null;
            for (var depth = 0; depth < 4; depth++)
            {
                if (CM_Get_Parent(out var parent, node, 0) != 0) return null;
                node = parent;
                if (CM_Get_Device_IDW(node, buffer, 512, 0) != 0) return null;
                var id = new string(buffer);
                if (id.StartsWith("USB\\VID_", StringComparison.OrdinalIgnoreCase) && !id.Contains("&MI_", StringComparison.OrdinalIgnoreCase))
                    return id;
            }
        }
        return null;
    }

    private static IMMDeviceEnumerator Enumerator() => (IMMDeviceEnumerator)new MMDeviceEnumerator();

    /// <summary>Lets a COM object go now instead of at the next garbage collection (handles otherwise pile up between them).</summary>
    private static void Release(object? com)
    {
        if (com is not null && Marshal.IsComObject(com)) Marshal.ReleaseComObject(com);
    }

    // ── Core Audio COM interfaces (mmdeviceapi.h, propsys.h) ─────────────────

    [StructLayout(LayoutKind.Sequential)]
    internal struct PropertyKey(Guid format, uint id)
    {
        public Guid Format = format;
        public uint Id = id;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    internal struct PropVariant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public nint Pointer;
    }

    [LibraryImport("ole32.dll")]
    private static partial int PropVariantClear(ref PropVariant value);

    [LibraryImport("CfgMgr32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial uint CM_Locate_DevNodeW(out uint node, char* deviceId, uint flags);

    [LibraryImport("CfgMgr32.dll")]
    private static partial uint CM_Get_Parent(out uint parent, uint node, uint flags);

    [LibraryImport("CfgMgr32.dll")]
    private static unsafe partial uint CM_Get_Device_IDW(uint node, char* buffer, uint length, uint flags);

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumerator;

    [ComImport, Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")]
    private class PolicyConfigClient;

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(AudioFlow flow, uint stateMask, out IMMDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(AudioFlow flow, AudioRole role, out IMMDevice device);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
        [PreserveSig] int RegisterEndpointNotificationCallback(nint client);
        [PreserveSig] int UnregisterEndpointNotificationCallback(nint client);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint context, nint parameters, [MarshalAs(UnmanagedType.IUnknown)] out object instance);
        [PreserveSig] int OpenPropertyStore(uint access, out IPropertyStore store);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out uint state);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
        [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
        [PreserveSig] int Commit();
    }

    /// <summary>Undocumented but stable since Windows 7; the order of its methods matters.</summary>
    [ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat(nint id, nint format);
        [PreserveSig] int GetDeviceFormat(nint id, int defaultFormat, nint format);
        [PreserveSig] int ResetDeviceFormat(nint id);
        [PreserveSig] int SetDeviceFormat(nint id, nint endpointFormat, nint mixFormat);
        [PreserveSig] int GetProcessingPeriod(nint id, int defaultPeriod, nint defaultTime, nint minimumTime);
        [PreserveSig] int SetProcessingPeriod(nint id, nint period);
        [PreserveSig] int GetShareMode(nint id, nint mode);
        [PreserveSig] int SetShareMode(nint id, nint mode);
        [PreserveSig] int GetPropertyValue(nint id, int fxStore, nint key, nint value);
        [PreserveSig] int SetPropertyValue(nint id, int fxStore, nint key, nint value);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, AudioRole role);
        [PreserveSig] int SetEndpointVisibility(nint id, int visible);
    }

    /// <summary>The endpoint behind an id, for clients that open a stream on it (the TestGame).</summary>
    internal static IMMDevice? Device(string id) => Enumerator().GetDevice(id, out var device) == 0 ? device : null;
}

/// <summary>
/// Keeps the default sound devices where they were when a virtual controller with a sound device plugs in: Windows may
/// make a newly arrived device the default, which would send the PC's sound to the controller. Takes a snapshot before
/// the plug-in and puts back any default that moved to a device which was not there before.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class AudioDefaultsGuard
{
    private readonly Dictionary<(AudioFlow, AudioRole), string?> _defaults = [];
    private readonly HashSet<string> _known = new(StringComparer.OrdinalIgnoreCase);

    private AudioDefaultsGuard()
    {
    }

    public static AudioDefaultsGuard Snapshot()
    {
        var guard = new AudioDefaultsGuard();
        foreach (var flow in (AudioFlow[])[AudioFlow.Render, AudioFlow.Capture])
        {
            foreach (var endpoint in AudioEndpoints.List(flow)) guard._known.Add(endpoint.Id);
            foreach (var role in Enum.GetValues<AudioRole>()) guard._defaults[(flow, role)] = AudioEndpoints.DefaultId(flow, role);
        }
        return guard;
    }

    /// <summary>Puts back defaults that moved to a new device. Returns how many were restored.</summary>
    public int Restore()
    {
        var restored = 0;
        foreach (var ((flow, role), before) in _defaults)
        {
            if (before is null) continue;
            var now = AudioEndpoints.DefaultId(flow, role);
            if (now is null || string.Equals(now, before, StringComparison.OrdinalIgnoreCase) || _known.Contains(now)) continue;
            if (AudioEndpoints.SetDefault(before, role)) restored++;
            Log.Information("Default {Flow} device ({Role}) moved to a new device; put back", flow, role);
        }
        return restored;
    }
}
