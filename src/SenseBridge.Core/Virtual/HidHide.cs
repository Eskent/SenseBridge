using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;
using SenseBridge.Recovery;
using Serilog;

namespace SenseBridge.Virtual;

/// <summary>HidHide's settings: who may see hidden devices, which devices are hidden, and whether hiding is on.</summary>
public interface IHidHideDriver
{
    bool Available { get; }
    IReadOnlyList<string> GetAllowedApps();
    void SetAllowedApps(IReadOnlyList<string> apps);
    IReadOnlyList<string> GetHiddenDevices();
    void SetHiddenDevices(IReadOnlyList<string> devices);
    bool GetActive();
    void SetActive(bool on);

    /// <summary>Inverse mode: the app list names apps that may <i>not</i> see hidden devices.</summary>
    bool GetInverse();
}

/// <summary>
/// HidHide's public control device <c>\\.\HidHide</c> (IOCTLs as in <c>refs/HidHide</c> and
/// <c>Nefarius.Drivers.HidHide</c>, MIT; facts as used by <c>refs/dsz/.../virt/hidhide.rs</c>). Lists are UTF-16
/// multi-strings. Its device grants read and write to everyone, so no administrator rights are needed.
/// </summary>
public sealed class HidHideDriver : IHidHideDriver
{
    private const uint DeviceType = 32769;
    private static uint Code(uint function) => Win32Device.CtlCode(DeviceType, function, 0, 1);
    private static readonly uint GetWhitelist = Code(2048);
    private static readonly uint SetWhitelist = Code(2049);
    private static readonly uint GetBlacklist = Code(2050);
    private static readonly uint SetBlacklist = Code(2051);
    private static readonly uint GetActiveCode = Code(2052);
    private static readonly uint SetActiveCode = Code(2053);
    private static readonly uint GetInverseCode = Code(2054);

    public bool Available
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return false;
            try
            {
                using var _ = Open();
                return true;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                return false;
            }
        }
    }

    public IReadOnlyList<string> GetAllowedApps() => GetList(GetWhitelist);
    public void SetAllowedApps(IReadOnlyList<string> apps) => SetList(SetWhitelist, apps);
    public IReadOnlyList<string> GetHiddenDevices() => GetList(GetBlacklist);
    public void SetHiddenDevices(IReadOnlyList<string> devices) => SetList(SetBlacklist, devices);
    public bool GetActive() => GetBool(GetActiveCode);
    public void SetActive(bool on) => SetBool(SetActiveCode, on);
    public bool GetInverse() => GetBool(GetInverseCode);

    /// <summary>The control device takes one handle at a time; wait briefly while another program holds it.</summary>
    private static SafeFileHandle Open()
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return Win32Device.Open(@"\\.\HidHide", overlapped: false);
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 5 && attempt < 100)
            {
                Thread.Sleep(2);
            }
        }
    }

    private static List<string> GetList(uint code)
    {
        using var h = Open();
        var need = Win32Device.Control(h, code, [], []);
        if (need == 0) return [];
        var buffer = new byte[Math.Min(need, 1 << 16)];
        var n = Win32Device.Control(h, code, [], buffer);
        return Encoding.Unicode.GetString(buffer, 0, Math.Min(n, buffer.Length))
            .Split('\0', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
    }

    private static void SetList(uint code, IReadOnlyList<string> items)
    {
        var text = string.Concat(items.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s + "\0")) + "\0";
        using var h = Open();
        Win32Device.Control(h, code, Encoding.Unicode.GetBytes(text), []);
    }

    private static bool GetBool(uint code)
    {
        using var h = Open();
        Span<byte> b = stackalloc byte[1];
        Win32Device.Control(h, code, [], b);
        return b[0] != 0;
    }

    private static void SetBool(uint code, bool value)
    {
        using var h = Open();
        Win32Device.Control(h, code, [value ? (byte)1 : (byte)0], []);
    }
}

/// <summary>What SenseBridge added to HidHide, so exactly that can be taken back.</summary>
public sealed record HidHideChanges(string[] DevicesAdded, string? AppAdded, bool Activated)
{
    public bool IsEmpty => DevicesAdded.Length == 0 && AppAdded is null && !Activated;
}

/// <summary>
/// Hides a real controller from games while a virtual one stands in for it (SPEC §10.2). Every change is written to the
/// rollback journal <b>before</b> it is made (kind <see cref="Kind"/>), and undone on exit, after a crash and by
/// Panic restore — including the allow-list entry for SenseBridge itself (SPEC §3.5: everything is rolled back).
/// </summary>
public sealed class HidHideService(IHidHideDriver driver, SystemJournal journal) : IRollbackHandler
{
    public const string Kind = "hidhide";

    string IRollbackHandler.Kind => Kind;

    public bool Available => driver.Available;

    /// <summary>
    /// Hides <paramref name="instanceIds"/> from every program except <paramref name="allowedExe"/>. Returns the
    /// journal entry id to pass to <see cref="Restore"/>, or null when nothing had to change.
    /// </summary>
    public string? Hide(IReadOnlyList<string> instanceIds, string allowedExe)
    {
        var apps = driver.GetAllowedApps();
        var devices = driver.GetHiddenDevices();
        // With inverse mode on the list names apps that may NOT see hidden devices: then adding ourselves would hide
        // the controller from SenseBridge. Leave it alone.
        var dos = driver.GetInverse() ? null : Win32Device.DosDevicePath(allowedExe);
        var appAdded = dos is not null && !apps.Contains(dos, StringComparer.OrdinalIgnoreCase) ? dos : null;
        var devicesAdded = instanceIds.Where(id => !devices.Contains(id, StringComparer.OrdinalIgnoreCase)).ToArray();
        var activate = !driver.GetActive();
        var changes = new HidHideChanges(devicesAdded, appAdded, activate);
        if (changes.IsEmpty) return null;

        // Journal first: a crash between here and the end still gets rolled back.
        var id = journal.Record(Kind, JsonSerializer.Serialize(changes, HidHideJson.Default.HidHideChanges));
        // Allow ourselves before hiding, or a reconnect would lose the controller.
        if (appAdded is not null) driver.SetAllowedApps([.. apps, appAdded]);
        if (devicesAdded.Length > 0) driver.SetHiddenDevices([.. devices, .. devicesAdded]);
        if (activate) driver.SetActive(true);
        Log.Information("HidHide: hid {Count} device(s), allowed SenseBridge: {Allowed}, turned on: {Activated}",
            devicesAdded.Length, appAdded is not null, activate);
        return id;
    }

    /// <summary>Takes back what <see cref="Hide"/> changed and closes its journal entry. False if HidHide refused.</summary>
    public bool Restore(string journalId) => journal.Revert(journalId);

    bool IRollbackHandler.Revert(JournalEntry entry)
    {
        var changes = JsonSerializer.Deserialize(entry.Data, HidHideJson.Default.HidHideChanges);
        if (changes is null || changes.IsEmpty) return true;
        if (!driver.Available)
        {
            // Uninstalled since: nothing is hidden any more.
            Log.Warning("HidHide is gone; nothing to restore");
            return true;
        }
        // Devices first, then hiding off, then the allow-list entry: the controller never vanishes for SenseBridge.
        if (changes.DevicesAdded.Length > 0)
            driver.SetHiddenDevices([.. driver.GetHiddenDevices().Where(d => !changes.DevicesAdded.Contains(d, StringComparer.OrdinalIgnoreCase))]);
        if (changes.Activated) driver.SetActive(false);
        if (changes.AppAdded is not null)
            driver.SetAllowedApps([.. driver.GetAllowedApps().Where(a => !string.Equals(a, changes.AppAdded, StringComparison.OrdinalIgnoreCase))]);
        Log.Information("HidHide: restored ({Count} device(s))", changes.DevicesAdded.Length);
        return true;
    }
}

[JsonSerializable(typeof(HidHideChanges))]
internal sealed partial class HidHideJson : JsonSerializerContext;
