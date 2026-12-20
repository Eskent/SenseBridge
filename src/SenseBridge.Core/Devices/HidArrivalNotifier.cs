using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Serilog;

namespace SenseBridge.Devices;

/// <summary>
/// Instant hotplug: Windows calls us when any HID interface arrives or leaves
/// (<c>CM_Register_Notification</c>, filter = device interface class <c>GUID_DEVINTERFACE_HID</c>).
/// The callback runs on a system thread; it only raises <see cref="Changed"/>, which must return quickly.
/// </summary>
public sealed unsafe partial class HidArrivalNotifier : IDisposable
{
    // {4D1E55B2-F16F-11CF-88CB-001111000030} — hidclass.h
    private static readonly Guid GuidDevInterfaceHid = new(0x4D1E55B2, 0xF16F, 0x11CF, 0x88, 0xCB, 0x00, 0x11, 0x11, 0x00, 0x00, 0x30);

    private const uint CmNotifyFilterTypeDeviceInterface = 0;
    private const uint CrSuccess = 0;

    private GCHandle _self;
    private nint _handle;

    public event Action? Changed;

    public bool IsActive => _handle != 0;

    /// <summary>Registers for notifications. Returns false (and logs) if Windows refuses; polling still works then.</summary>
    public bool Start()
    {
        if (_handle != 0) return true;
        _self = GCHandle.Alloc(this);
        var filter = new CmNotifyFilter
        {
            CbSize = (uint)sizeof(CmNotifyFilter),
            FilterType = CmNotifyFilterTypeDeviceInterface,
            ClassGuid = GuidDevInterfaceHid,
        };
        var cr = CM_Register_Notification(&filter, GCHandle.ToIntPtr(_self), &OnNotify, out _handle);
        if (cr != CrSuccess)
        {
            Log.Warning("CM_Register_Notification failed (CONFIGRET {Code}); falling back to polling only", cr);
            _self.Free();
            _handle = 0;
            return false;
        }
        Log.Debug("HID arrival notifications registered");
        return true;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint OnNotify(nint notify, nint context, uint action, nint eventData, uint eventDataSize)
    {
        try
        {
            if (GCHandle.FromIntPtr(context).Target is HidArrivalNotifier self)
                self.Changed?.Invoke();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Hotplug callback failed");
        }
        return 0; // ERROR_SUCCESS
    }

    public void Dispose()
    {
        if (_handle != 0)
        {
            // Blocks until in-flight callbacks finish, so freeing the handle afterwards is safe.
            _ = CM_Unregister_Notification(_handle);
            _handle = 0;
        }
        if (_self.IsAllocated) _self.Free();
    }

    // CM_NOTIFY_FILTER (cfgmgr32.h): 4 DWORDs, then a union whose largest member is WCHAR[200] (MAX_DEVICE_ID_LEN).
    [StructLayout(LayoutKind.Explicit, Size = 16 + 200 * 2)]
    private struct CmNotifyFilter
    {
        [FieldOffset(0)] public uint CbSize;
        [FieldOffset(4)] public uint Flags;
        [FieldOffset(8)] public uint FilterType;
        [FieldOffset(12)] public uint Reserved;
        [FieldOffset(16)] public Guid ClassGuid;
    }

    [LibraryImport("CfgMgr32.dll")]
    private static partial uint CM_Register_Notification(
        CmNotifyFilter* filter,
        nint context,
        delegate* unmanaged[Stdcall]<nint, nint, uint, nint, uint, uint> callback,
        out nint notifyContext);

    [LibraryImport("CfgMgr32.dll")]
    private static partial uint CM_Unregister_Notification(nint notifyContext);
}
