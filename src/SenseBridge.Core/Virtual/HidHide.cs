using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using SenseBridge.Recovery;
using Serilog;

namespace SenseBridge.Virtual;

/// <summary>Whether SenseBridge can talk to HidHide right now.</summary>
public enum HidHideState
{
    Ready = 0,

    /// <summary>
    /// Installed, but another program holds its control device: it takes one client at a time, and the HidHide
    /// Configuration Client keeps it for as long as its window is open.
    /// </summary>
    Busy,

    NotInstalled,
}

/// <summary>HidHide is installed but held by another program (its settings app); SenseBridge must not act as if it were missing.</summary>
public sealed class HidHideBusyException()
    : IOException("HidHide is open in another program (HidHide Configuration Client). Close it and try again.");

/// <summary>HidHide's settings: who may see hidden devices, which devices are hidden, and whether hiding is on.</summary>
public interface IHidHideDriver
{
    HidHideState State { get; }

    /// <summary>The calls below throw <see cref="HidHideBusyException"/> while another program holds HidHide.</summary>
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
/// multi-strings. Its device grants read and write to everyone, so no administrator rights are needed, but it is
/// exclusive (<c>WdfDeviceInitSetExclusive</c> in <c>ControlDevice.c</c>): one handle at a time.
/// </summary>
public sealed class HidHideDriver : IHidHideDriver
{
    private const uint DeviceType = 32769;
    private const int FileNotFound = 2, PathNotFound = 3, AccessDenied = 5, SharingViolation = 32;
    private static uint Code(uint function) => Win32Device.CtlCode(DeviceType, function, 0, 1);

    private static readonly uint GetWhitelist = Code(2048);
    private static readonly uint SetWhitelist = Code(2049);
    private static readonly uint GetBlacklist = Code(2050);
    private static readonly uint SetBlacklist = Code(2051);
    private static readonly uint GetActiveCode = Code(2052);
    private static readonly uint SetActiveCode = Code(2053);
    private static readonly uint GetInverseCode = Code(2054);

    public HidHideState State
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return HidHideState.NotInstalled;
            try
            {
                using var _ = Open();
                return HidHideState.Ready;
            }
            catch (HidHideBusyException)
            {
                return HidHideState.Busy;
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode is FileNotFound or PathNotFound)
            {
                return HidHideState.NotInstalled;
            }
            catch (Win32Exception ex)
            {
                // Something else stands in the way: treat it as held, never as gone, so nothing is forgotten.
                Log.Warning(ex, "HidHide's control device could not be opened");
                return HidHideState.Busy;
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

    /// <summary>Waits a little while another program holds the device, then gives up with <see cref="HidHideBusyException"/>.</summary>
    private static SafeFileHandle Open()
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return Win32Device.Open(@"\\.\HidHide", overlapped: false);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode is AccessDenied or SharingViolation)
            {
                if (attempt >= 30) throw new HidHideBusyException();
                Thread.Sleep(10);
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

/// <summary>What SenseBridge added to HidHide, so exactly that can be taken back. The JSON keeps preview.3's shape.</summary>
public sealed record HidHideChanges(string[] DevicesAdded, string? AppAdded, bool Activated)
{
    public bool IsEmpty => DevicesAdded.Length == 0 && AppAdded is null && !Activated;
}

/// <summary>One controller kept hidden by <see cref="HidHideService.Hide"/>; give it back to <see cref="HidHideService.Restore"/>.</summary>
public sealed class HidHideLease
{
    internal HidHideLease(string? deviceEntry) => DeviceEntry = deviceEntry;

    internal string? DeviceEntry { get; }

    internal bool Released { get; set; }
}

/// <summary>
/// Hides real controllers from games while virtual ones stand in for them (SPEC §10.2). Every change is written to the
/// rollback journal <b>before</b> it is made (kind <see cref="Kind"/>) and undone on exit, after a crash and by Panic
/// restore. Each controller has its own entry; the changes all of them share (SenseBridge on the allow-list, hiding
/// switched on) have one more, taken back with the last controller. While another program holds HidHide nothing is
/// forgotten: hiding is refused, and a restore stays pending until <see cref="RetryPending"/> gets through.
/// </summary>
public sealed partial class HidHideService(IHidHideDriver driver, SystemJournal journal) : IRollbackHandler, IRecoveredRollback
{
    public const string Kind = "hidhide";

    private readonly Lock _lock = new();
    private readonly HashSet<string> _pending = [];
    private string? _sharedEntry;
    private bool _hasShared;
    private int _leases;

    string IRollbackHandler.Kind => Kind;

    public HidHideState State => driver.State;

    /// <summary>HidHide was busy while SenseBridge tried to show a controller again; <see cref="RetryPending"/> finishes it.</summary>
    public event Action? RestoreBlocked;

    /// <summary>Restores that HidHide refused while busy and that <see cref="RetryPending"/> still has to do.</summary>
    public bool HasPending
    {
        get
        {
            lock (_lock) return _pending.Count > 0;
        }
    }

    /// <summary>
    /// Hides <paramref name="instanceIds"/> from every program except <paramref name="allowedExe"/>. Returns null when
    /// HidHide is not installed (games will see the real controller too). Throws <see cref="HidHideBusyException"/>
    /// while another program holds HidHide: nothing is changed then.
    /// </summary>
    public HidHideLease? Hide(IReadOnlyList<string> instanceIds, string allowedExe)
    {
        lock (_lock)
        {
            switch (driver.State)
            {
                case HidHideState.NotInstalled:
                    return null;
                case HidHideState.Busy:
                    throw new HidHideBusyException();
            }
            // Finish what earlier restores left first: a new lease must not lean on an old entry that a retry undoes
            // a moment later (hiding off under a running emulation).
            RetryPendingLocked();
            journal.RevertAll("hiding again", includeOwn: false);
            if (_pending.Count > 0 || journal.HasOrphansOf(Kind)) throw new HidHideBusyException();

            string? deviceEntry = null;
            var sharedNow = false;
            try
            {
                var activate = false;
                if (!_hasShared)
                {
                    // With inverse mode on, the list names apps that may NOT see hidden devices: adding ourselves would
                    // hide the controller from SenseBridge. Leave it alone then.
                    var apps = driver.GetAllowedApps();
                    var dos = driver.GetInverse() ? null : Win32Device.DosDevicePath(allowedExe);
                    var appAdded = dos is not null && !apps.Contains(dos, StringComparer.OrdinalIgnoreCase) ? dos : null;
                    activate = !driver.GetActive();
                    var shared = new HidHideChanges([], appAdded, activate);
                    // Journal first: a crash between here and the end still gets rolled back.
                    _sharedEntry = shared.IsEmpty ? null : journal.Record(Kind, Serialize(shared));
                    _hasShared = sharedNow = true;
                    // Allow ourselves before hiding, or a reconnect would lose the controller.
                    if (appAdded is not null) driver.SetAllowedApps([.. apps, appAdded]);
                }

                var devices = driver.GetHiddenDevices();
                var added = instanceIds.Where(id => !devices.Contains(id, StringComparer.OrdinalIgnoreCase)).ToArray();
                if (added.Length > 0)
                {
                    deviceEntry = journal.Record(Kind, Serialize(new HidHideChanges(added, null, false)));
                    driver.SetHiddenDevices([.. devices, .. added]);
                }
                if (activate) driver.SetActive(true);
                _leases++;
                Log.Information("HidHide: hid {Count} device(s), allowed SenseBridge: {Allowed}, turned on: {Activated}",
                    added.Length, sharedNow && _sharedEntry is not null, activate);
                return new HidHideLease(deviceEntry);
            }
            catch
            {
                // Take back what this call did; whatever HidHide refuses stays in the journal.
                if (deviceEntry is not null) RevertOrKeep(deviceEntry);
                if (sharedNow) ReleaseShared();
                throw;
            }
        }
    }

    /// <summary>
    /// Shows the lease's controller to games again; with the last lease, the shared changes go too. False when HidHide
    /// was busy: the journal keeps the change and <see cref="RetryPending"/> finishes it later.
    /// </summary>
    public bool Restore(HidHideLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        lock (_lock)
        {
            if (lease.Released) return true;
            lease.Released = true;
            var ok = lease.DeviceEntry is null || RevertOrKeep(lease.DeviceEntry);
            if (--_leases <= 0)
            {
                _leases = 0;
                ok &= ReleaseShared();
            }
            return ok;
        }
    }

    /// <summary>Tries again the restores HidHide refused while busy. True when none is left.</summary>
    public bool RetryPending()
    {
        lock (_lock) return RetryPendingLocked();
    }

    private bool RetryPendingLocked()
    {
        if (_pending.Count == 0) return true;
        foreach (var id in _pending.ToArray())
        {
            if (journal.Revert(id)) _pending.Remove(id);
        }
        if (_pending.Count == 0) Log.Information("HidHide: pending restores done");
        return _pending.Count == 0;
    }

    /// <summary>
    /// Sony controllers hidden in HidHide (while hiding is on) that no journal entry explains: the user or another program
    /// hid them, so SenseBridge only offers to show them. Empty while HidHide is busy or missing.
    /// </summary>
    public IReadOnlyList<string> HiddenByOthers()
    {
        lock (_lock) return HiddenByOthersLocked();
    }

    private IReadOnlyList<string> HiddenByOthersLocked()
    {
        try
        {
            if (driver.State != HidHideState.Ready || !driver.GetActive()) return [];
            var ours = journal.Entries.Where(e => e.Kind == Kind)
                .SelectMany(e => Deserialize(e.Data)?.DevicesAdded ?? [])
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            return [.. driver.GetHiddenDevices().Where(d => IsSonyController(d) && !ours.Contains(d))];
        }
        catch (Exception ex) when (ex is IOException or Win32Exception)
        {
            Log.Warning(ex, "HidHide's list could not be read");
            return [];
        }
    }

    /// <summary>
    /// The user asked to show these controllers to games: they leave HidHide's list. Not journalled, as it undoes
    /// someone else's setting at the user's request. False while HidHide is busy.
    /// </summary>
    public bool ShowToGames(IReadOnlyList<string> instanceIds)
    {
        lock (_lock) return ShowToGamesLocked(instanceIds);
    }

    private bool ShowToGamesLocked(IReadOnlyList<string> instanceIds)
    {
        try
        {
            if (driver.State != HidHideState.Ready) return false;
            driver.SetHiddenDevices([.. driver.GetHiddenDevices().Where(d => !instanceIds.Contains(d, StringComparer.OrdinalIgnoreCase))]);
            Log.Information("HidHide: {Count} controller(s) hidden by another program shown to games at the user's request", instanceIds.Count);
            return true;
        }
        catch (Exception ex) when (ex is IOException or Win32Exception)
        {
            Log.Warning(ex, "HidHide refused to show the controllers");
            return false;
        }
    }

    /// <summary>A DualSense, DualSense Edge or DualShock 4 by its device instance path (USB or Bluetooth).</summary>
    public static bool IsSonyController(string instancePath) => SonyVendor().IsMatch(instancePath);

    bool IRollbackHandler.Revert(JournalEntry entry)
    {
        var changes = Deserialize(entry.Data);
        if (changes is null || changes.IsEmpty) return true;
        if (entry.Recovered && Volatile.Read(ref _leases) > 0)
        {
            // An old entry from the damaged journal while controllers are hidden now: undoing it would switch hiding off
            // under the running emulation. It waits until emulation stops.
            Log.Information("HidHide: a recovered entry waits while emulation runs");
            return false;
        }
        switch (driver.State)
        {
            case HidHideState.NotInstalled:
                Log.Warning("HidHide is gone; nothing to restore");
                return true;
            case HidHideState.Busy:
                Log.Warning("HidHide is held by another program; the change stays in the journal until it is free");
                RestoreBlocked?.Invoke();
                return false;
        }
        try
        {
            // Devices first, then hiding off, then the allow-list entry: the controller never vanishes for SenseBridge.
            RemoveDevices(changes.DevicesAdded);
            if (changes.Activated) driver.SetActive(false);
            if (changes.AppAdded is not null)
                driver.SetAllowedApps([.. driver.GetAllowedApps().Where(a => !string.Equals(a, changes.AppAdded, StringComparison.OrdinalIgnoreCase))]);
            Log.Information("HidHide: restored ({Count} device(s), hiding off: {Off}, allow-list entry: {App})",
                changes.DevicesAdded.Length, changes.Activated, changes.AppAdded is not null);
            return true;
        }
        catch (HidHideBusyException)
        {
            RestoreBlocked?.Invoke();
            return false;
        }
    }

    /// <summary>
    /// For an entry read back from the journal's backup: the controllers are shown to games at once (always safe), while
    /// switching hiding off or editing the allow-list waits for the user (someone may have changed them since).
    /// </summary>
    string? IRecoveredRollback.RevertSafePart(JournalEntry entry)
    {
        var changes = Deserialize(entry.Data);
        if (changes is null || changes.IsEmpty) return null;
        switch (driver.State)
        {
            case HidHideState.NotInstalled:
                return null;
            case HidHideState.Busy:
                RestoreBlocked?.Invoke();
                throw new HidHideBusyException();
        }
        RemoveDevices(changes.DevicesAdded);
        var rest = changes with { DevicesAdded = [] };
        return rest.IsEmpty ? null : Serialize(rest);
    }

    private void RemoveDevices(string[] devices)
    {
        if (devices.Length == 0) return;
        driver.SetHiddenDevices([.. driver.GetHiddenDevices().Where(d => !devices.Contains(d, StringComparer.OrdinalIgnoreCase))]);
    }

    private bool ReleaseShared()
    {
        var ok = _sharedEntry is null || RevertOrKeep(_sharedEntry);
        _sharedEntry = null;
        _hasShared = false;
        return ok;
    }

    private bool RevertOrKeep(string id)
    {
        if (journal.Revert(id)) return true;
        _pending.Add(id);
        return false;
    }

    private static string Serialize(HidHideChanges changes) => JsonSerializer.Serialize(changes, HidHideJson.Default.HidHideChanges);

    private static HidHideChanges? Deserialize(string data)
    {
        try
        {
            return JsonSerializer.Deserialize(data, HidHideJson.Default.HidHideChanges) is { } c
                ? c with { DevicesAdded = c.DevicesAdded ?? [] }
                : null;
        }
        catch (JsonException ex)
        {
            Log.Error(ex, "A HidHide journal entry is unreadable");
            return null;
        }
    }

    [GeneratedRegex(@"VID(_|&0002)054C", RegexOptions.IgnoreCase)]
    private static partial Regex SonyVendor();
}

[JsonSerializable(typeof(HidHideChanges))]
internal sealed partial class HidHideJson : JsonSerializerContext;
