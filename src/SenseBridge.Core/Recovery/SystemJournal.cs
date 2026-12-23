using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SenseBridge.Logging;
using SenseBridge.Settings;
using Serilog;

namespace SenseBridge.Recovery;

/// <summary>One system change that must be undone (e.g. "HidHide: device X hidden").</summary>
public sealed record JournalEntry(string Id, string Kind, string Data, DateTime CreatedUtc)
{
    /// <summary>The process that made the change; while it runs, only it undoes the change. Null in entries from 0.1.0-preview.3.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int? OwnerPid { get; init; }

    /// <summary>When the owner started, so a later process with the same id is not taken for it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public DateTime? OwnerStartUtc { get; init; }

    /// <summary>
    /// Read back from the journal's backup after the journal file was found damaged: SenseBridge may have undone part of
    /// it already, so only the safe part is undone without asking (<see cref="IRecoveredRollback"/>).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Recovered { get; init; }
}

/// <summary>Knows how to undo one kind of journal entry.</summary>
public interface IRollbackHandler
{
    string Kind { get; }

    /// <summary>Undo the change. Return false if it could not be undone (the entry stays for the next attempt).</summary>
    bool Revert(JournalEntry entry);
}

/// <summary>A handler that can undo the safe part of a <see cref="JournalEntry.Recovered"/> entry without asking.</summary>
public interface IRecoveredRollback
{
    /// <summary>
    /// Undoes only what is certainly SenseBridge's and harmless to take back. Returns the entry's data for what is left to
    /// the user (null when nothing is), or throws when even the safe part could not be undone now.
    /// </summary>
    string? RevertSafePart(JournalEntry entry);
}

/// <summary>Who writes the journal and how its owners are checked (tests replace these).</summary>
public sealed record JournalOptions
{
    /// <summary>The process recorded as the owner of new entries.</summary>
    public (int Pid, DateTime StartUtc) Owner { get; init; } = SystemJournal.CurrentProcess;

    /// <summary>Whether a recorded owner still runs.</summary>
    public Func<int, DateTime, bool> IsAlive { get; init; } = SystemJournal.ProcessIsAlive;

    /// <summary>
    /// Whether the owner of entries without one (written by 0.1.0-preview.3, always its host) still runs. The host itself
    /// answers false: it is the only host. The default is false.
    /// </summary>
    public Func<bool> LegacyOwnerAlive { get; init; } = () => false;

    /// <summary>How long a file held by another program is retried.</summary>
    public TimeSpan? BusyWait { get; init; }
}

/// <summary>
/// Write-ahead journal of system changes (ARCHITECTURE.md "Rollback"): an entry is recorded <b>before</b> the change
/// is applied and removed after it is reverted. Every entry names the process that owns it; entries of processes that
/// are gone are reverted on exit, on the next start, by the guard, by the CLI and by Panic restore, while a running owner
/// keeps its own. The file is written through to the disk and swapped in one step, the previous version stays as
/// <c>.bak</c>, and a lock shared by all SenseBridge processes keeps their writes apart.
/// </summary>
public sealed class SystemJournal : IDisposable
{
    private readonly string _path;
    private readonly JournalOptions _options;
    private readonly Lock _lock = new();
    private readonly Mutex? _fileLock;
    private readonly Dictionary<string, IRollbackHandler> _handlers = new(StringComparer.Ordinal);

    public SystemJournal(string? path = null, JournalOptions? options = null)
    {
        _path = Path.GetFullPath(path ?? Path.Combine(AppLog.DataDirectory, "journal.json"));
        _options = options ?? new JournalOptions();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_path.ToUpperInvariant())), 0, 8);
        try
        {
            _fileLock = new Mutex(false, $@"Local\SenseBridge.Journal.{hash}");
        }
        catch (UnauthorizedAccessException)
        {
            // Created by a SenseBridge process with administrator rights: go on without the shared lock.
            Log.Warning("System journal lock belongs to an elevated process; working without it");
        }
    }

    /// <summary>This process as a journal owner.</summary>
    public static (int Pid, DateTime StartUtc) CurrentProcess { get; } = (Environment.ProcessId, StartOf(Process.GetCurrentProcess()));

    public string FilePath => _path;
    public string BackupPath => _path + ".bak";

    /// <summary>A change was recorded (raised after the entry is on disk): the host makes sure a guard watches it.</summary>
    public event Action? Recorded;

    /// <summary>True once the journal file was found damaged; its entries were then read back from the backup.</summary>
    public bool Damaged { get; private set; }

    public void RegisterHandler(IRollbackHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        lock (_lock) _handlers[handler.Kind] = handler;
    }

    /// <summary>All entries. Never throws: a journal that stays unreadable is logged and reads as empty.</summary>
    public IReadOnlyList<JournalEntry> Entries
    {
        get
        {
            try
            {
                return Locked(Load);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "System journal could not be read");
                return [];
            }
        }
    }

    /// <summary>Entries read back from the backup that still wait for the user's answer.</summary>
    public IReadOnlyList<JournalEntry> RecoveredEntries => [.. Entries.Where(e => e.Recovered)];

    /// <summary>
    /// Records a change that is about to be applied and returns the entry id. Throws when the journal cannot be written:
    /// the change must not be made then.
    /// </summary>
    public string Record(string kind, string data)
    {
        var entry = new JournalEntry(Guid.NewGuid().ToString("N"), kind, data, DateTime.UtcNow)
        {
            OwnerPid = _options.Owner.Pid,
            OwnerStartUtc = _options.Owner.StartUtc,
        };
        Locked(() =>
        {
            var all = Load();
            all.Add(entry);
            Save(all);
            return 0;
        });
        Recorded?.Invoke();
        return entry.Id;
    }

    /// <summary>Removes an entry after its change was undone normally. Never throws.</summary>
    public void Complete(string id)
    {
        TryLocked(() =>
        {
            var all = Load();
            if (all.RemoveAll(e => e.Id == id) > 0) Save(all);
            return 0;
        }, 0, "completing an entry");
    }

    /// <summary>
    /// Undoes one change now (a feature switched off) and removes its entry. False when it could not be undone; the
    /// entry then stays for the next exit, start or Panic restore. Never throws.
    /// </summary>
    public bool Revert(string id) => TryLocked(() =>
    {
        var all = Load();
        var entry = all.Find(e => e.Id == id);
        if (entry is null) return true;
        if (!TryRevert(entry)) return false;
        all.Remove(entry);
        Save(all);
        return true;
    }, false, "reverting an entry");

    /// <summary>
    /// Reverts every entry that is not owned by another running process (newest first); with <paramref name="includeOwn"/>
    /// false, this process's own entries stay too (a retry while its changes are in use). Entries read back from the
    /// backup only have their safe part undone. Returns (reverted, failed); failed counts entries left in the journal for
    /// a later attempt, including those another process still owns. Never throws.
    /// </summary>
    public (int Reverted, int Failed) RevertAll(string reason, bool includeOwn = true) => TryLocked(() =>
    {
        var all = Load();
        if (all.Count == 0) return (0, 0);
        var mine = all.Where(e => !OwnedElsewhere(e) && (includeOwn || !IsOwn(e))).ToList();
        if (mine.Count == 0) return (0, all.Count);
        Log.Warning("Reverting {Count} system change(s): {Reason}", mine.Count, reason);

        var reverted = 0;
        foreach (var entry in Enumerable.Reverse(mine))
        {
            var index = all.IndexOf(entry);
            if (entry.Recovered)
            {
                if (RevertSafePart(entry) is var (done, rest) && done)
                {
                    if (rest is null) all.RemoveAt(index);
                    else all[index] = entry with { Data = rest };
                }
                continue;
            }
            if (TryRevert(entry))
            {
                all.RemoveAt(index);
                reverted++;
            }
        }
        Save(all);
        return (reverted, all.Count);
    }, (0, 1), "reverting all entries");

    /// <summary>
    /// Panic restore: <paramref name="stop"/> ends whatever uses the changes, which undoes most of them, then the rest is
    /// reverted. Counts both, so the user reads how much was really undone. Returns (reverted, failed).
    /// </summary>
    public (int Reverted, int Failed) StopAndRevertAll(Action stop, string reason)
    {
        ArgumentNullException.ThrowIfNull(stop);
        var before = Entries.Count;
        stop();
        var failed = RevertAll(reason).Failed;
        return (Math.Max(0, before - failed), failed);
    }

    /// <summary>The user agreed to undo what the recovered entries describe. Returns (reverted, failed). Never throws.</summary>
    public (int Reverted, int Failed) RevertRecovered() => TryLocked(() =>
    {
        var all = Load();
        var reverted = 0;
        var failed = 0;
        foreach (var entry in all.Where(e => e.Recovered).Reverse().ToList())
        {
            if (TryRevert(entry))
            {
                all.Remove(entry);
                reverted++;
            }
            else
            {
                failed++;
            }
        }
        Save(all);
        return (reverted, failed);
    }, (0, 1), "reverting recovered entries");

    /// <summary>The user chose to keep things as they are: recovered entries are dropped without undoing them. Never throws.</summary>
    public void DiscardRecovered() => TryLocked(() =>
    {
        var all = Load();
        if (all.RemoveAll(e => e.Recovered) > 0) Save(all);
        Log.Information("Recovered journal entries dropped at the user's request");
        return 0;
    }, 0, "dropping recovered entries");

    public void Dispose() => _fileLock?.Dispose();

    /// <summary>
    /// Whether some entry is owned by no running process (left by a crash, or refused by a busy driver); recovered
    /// entries waiting for the user do not count.
    /// </summary>
    public bool HasOrphans => Entries.Any(e => !e.Recovered && !OwnedElsewhere(e) && !IsOwn(e));

    /// <summary>Like <see cref="HasOrphans"/>, for one kind of change.</summary>
    public bool HasOrphansOf(string kind) => Entries.Any(e => e.Kind == kind && !e.Recovered && !OwnedElsewhere(e) && !IsOwn(e));

    private bool IsOwn(JournalEntry entry) => entry.OwnerPid == _options.Owner.Pid && entry.OwnerStartUtc == _options.Owner.StartUtc;

    private bool OwnedElsewhere(JournalEntry entry)
    {
        if (entry.OwnerPid is not { } pid) return _options.LegacyOwnerAlive();
        if (pid == _options.Owner.Pid && entry.OwnerStartUtc == _options.Owner.StartUtc) return false;
        return _options.IsAlive(pid, entry.OwnerStartUtc ?? default);
    }

    private bool TryRevert(JournalEntry entry)
    {
        try
        {
            if (_handlers.TryGetValue(entry.Kind, out var handler) && handler.Revert(entry)) return true;
            Log.Error("No way to revert {Kind} entry {Id} now", entry.Kind, entry.Id);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Reverting {Kind} entry {Id} failed", entry.Kind, entry.Id);
        }
        return false;
    }

    private (bool Done, string? Remaining) RevertSafePart(JournalEntry entry)
    {
        if (!_handlers.TryGetValue(entry.Kind, out var handler) || handler is not IRecoveredRollback recovered)
            return (true, entry.Data); // nothing is safe to do without asking: the whole entry waits for the user
        try
        {
            return (true, recovered.RevertSafePart(entry));
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Undoing the safe part of recovered {Kind} entry {Id} failed", entry.Kind, entry.Id);
            return (false, null);
        }
    }

    private T Locked<T>(Func<T> action)
    {
        lock (_lock)
        {
            var owned = false;
            try
            {
                try
                {
                    owned = _fileLock?.WaitOne(TimeSpan.FromSeconds(5)) ?? false;
                }
                catch (AbandonedMutexException)
                {
                    owned = true; // a SenseBridge process died holding it; the file itself is always whole
                }
                if (!owned && _fileLock is not null) Log.Warning("System journal lock not free after 5 s; going on without it");
                return action();
            }
            finally
            {
                if (owned) _fileLock!.ReleaseMutex();
            }
        }
    }

    private T TryLocked<T>(Func<T> action, T onError, string what)
    {
        try
        {
            return Locked(action);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "System journal: {What} failed; entries stay for a later attempt", what);
            return onError;
        }
    }

    private List<JournalEntry> Load()
    {
        if (!File.Exists(_path))
        {
            // A replace that stopped halfway (power cut) leaves the new list as .tmp: that one counts.
            var temp = _path + ".tmp";
            if (File.Exists(temp) && TryParse(AtomicFile.ReadAllText(temp, _options.BusyWait), out var unfinished) && unfinished.Count > 0)
            {
                Log.Warning("System journal: an unfinished write was found and is used");
                File.Move(temp, _path);
                return unfinished;
            }
            // No journal means nothing to undo; an old backup must not bring entries back.
            if (File.Exists(BackupPath)) File.Delete(BackupPath);
            return [];
        }
        var text = AtomicFile.ReadAllText(_path, _options.BusyWait);
        if (TryParse(text, out var entries)) return entries;

        Damaged = true;
        var copy = _path + $".corrupt-{DateTime.Now:yyyyMMdd-HHmmss}";
        File.Copy(_path, copy, overwrite: true);
        List<JournalEntry> recovered = [];
        if (File.Exists(BackupPath) && TryParse(AtomicFile.ReadAllText(BackupPath, _options.BusyWait), out var backup))
            recovered = [.. backup.Select(e => e with { Recovered = true })];
        Log.Error("System journal is damaged (copy kept as {Copy}); {Count} entr(ies) read back from its backup", copy, recovered.Count);
        Save(recovered);
        return recovered;
    }

    private static bool TryParse(string text, out List<JournalEntry> entries)
    {
        try
        {
            entries = JsonSerializer.Deserialize(text, JournalJsonContext.Default.ListJournalEntry) ?? [];
            if (entries.Any(e => e is null || e.Id is null || e.Kind is null || e.Data is null)) throw new JsonException("incomplete entry");
            return true;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException)
        {
            entries = [];
            return false;
        }
    }

    private void Save(List<JournalEntry> entries)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        if (entries.Count == 0)
        {
            AtomicFile.Retry(() =>
            {
                File.Delete(_path);
                File.Delete(BackupPath);
                return 0;
            }, _options.BusyWait);
            return;
        }
        AtomicFile.WriteAllText(_path, JsonSerializer.Serialize(entries, JournalJsonContext.Default.ListJournalEntry), BackupPath, _options.BusyWait);
    }

    /// <summary>Whether a process with this id and start time still runs.</summary>
    public static bool ProcessIsAlive(int pid, DateTime startUtc)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            try
            {
                return Math.Abs((StartOf(process) - startUtc).TotalSeconds) < 2;
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
            {
                // No access to its start time (another user's or an elevated process): trust the name.
                return process.ProcessName.StartsWith("SenseBridge", StringComparison.OrdinalIgnoreCase)
                       || process.ProcessName.Equals("sensebridge", StringComparison.OrdinalIgnoreCase);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return false; // not running
        }
    }

    private static DateTime StartOf(Process process)
    {
        var start = process.StartTime.ToUniversalTime();
        // Stored to the millisecond, so a value read back from the file compares equal.
        return new DateTime(start.Ticks - start.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);
    }
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(List<JournalEntry>))]
internal sealed partial class JournalJsonContext : JsonSerializerContext;
