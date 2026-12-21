using System.Text.Json;
using System.Text.Json.Serialization;
using SenseBridge.Logging;
using Serilog;

namespace SenseBridge.Recovery;

/// <summary>One system change that must be undone (e.g. "HidHide: device X hidden"). Phase 4 adds the kinds.</summary>
public sealed record JournalEntry(string Id, string Kind, string Data, DateTime CreatedUtc);

/// <summary>Knows how to undo one kind of journal entry.</summary>
public interface IRollbackHandler
{
    string Kind { get; }

    /// <summary>Undo the change. Return false if it could not be undone (the entry stays for the next attempt).</summary>
    bool Revert(JournalEntry entry);
}

/// <summary>
/// Write-ahead journal of system changes (ARCHITECTURE.md "Rollback"): an entry is recorded <b>before</b> the change
/// is applied and removed after it is reverted. Leftover entries after a crash are reverted on the next start,
/// on clean exit, or by Panic restore (UI and <c>sensebridge panic-restore</c>).
/// </summary>
public sealed class SystemJournal
{
    private readonly string _path;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, IRollbackHandler> _handlers = new(StringComparer.Ordinal);

    public SystemJournal(string? path = null) => _path = path ?? Path.Combine(AppLog.DataDirectory, "journal.json");

    public void RegisterHandler(IRollbackHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        lock (_lock) _handlers[handler.Kind] = handler;
    }

    public IReadOnlyList<JournalEntry> Entries
    {
        get
        {
            lock (_lock) return Load();
        }
    }

    /// <summary>Records a change that is about to be applied. Returns the entry id.</summary>
    public string Record(string kind, string data)
    {
        var entry = new JournalEntry(Guid.NewGuid().ToString("N"), kind, data, DateTime.UtcNow);
        lock (_lock)
        {
            var all = Load();
            all.Add(entry);
            SaveLocked(all);
        }
        return entry.Id;
    }

    /// <summary>Removes an entry after its change was undone normally.</summary>
    public void Complete(string id)
    {
        lock (_lock)
        {
            var all = Load();
            if (all.RemoveAll(e => e.Id == id) > 0) SaveLocked(all);
        }
    }

    /// <summary>
    /// Undoes one change now (a feature switched off) and removes its entry. False when it could not be undone; the
    /// entry then stays for the next exit, start or Panic restore. Never throws.
    /// </summary>
    public bool Revert(string id)
    {
        lock (_lock)
        {
            var all = Load();
            var entry = all.Find(e => e.Id == id);
            if (entry is null) return true;
            try
            {
                if (!_handlers.TryGetValue(entry.Kind, out var h) || !h.Revert(entry))
                {
                    Log.Error("No way to revert {Kind} entry {Id}", entry.Kind, entry.Id);
                    return false;
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Reverting {Kind} entry {Id} failed", entry.Kind, entry.Id);
                return false;
            }
            all.Remove(entry);
            SaveLocked(all);
            return true;
        }
    }

    /// <summary>Reverts every entry (newest first). Returns (reverted, failed). Never throws.</summary>
    public (int Reverted, int Failed) RevertAll(string reason)
    {
        lock (_lock)
        {
            var all = Load();
            if (all.Count == 0) return (0, 0);
            Log.Warning("Reverting {Count} system change(s): {Reason}", all.Count, reason);

            var remaining = new List<JournalEntry>();
            var reverted = 0;
            foreach (var entry in Enumerable.Reverse(all))
            {
                var ok = false;
                try
                {
                    ok = _handlers.TryGetValue(entry.Kind, out var h) && h.Revert(entry);
                    if (!ok) Log.Error("No way to revert {Kind} entry {Id}", entry.Kind, entry.Id);
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Reverting {Kind} entry {Id} failed", entry.Kind, entry.Id);
                }
                if (ok) reverted++;
                else remaining.Insert(0, entry);
            }
            SaveLocked(remaining);
            return (reverted, remaining.Count);
        }
    }

    private List<JournalEntry> Load()
    {
        try
        {
            if (!File.Exists(_path)) return [];
            return JsonSerializer.Deserialize(File.ReadAllText(_path), JournalJsonContext.Default.ListJournalEntry) ?? [];
        }
        catch (JsonException ex)
        {
            Log.Error(ex, "System journal is unreadable; keeping a copy");
            File.Copy(_path, _path + $".corrupt-{DateTime.Now:yyyyMMdd-HHmmss}", overwrite: true);
            return [];
        }
    }

    private void SaveLocked(List<JournalEntry> entries)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        if (entries.Count == 0)
        {
            File.Delete(_path);
            return;
        }
        var temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(entries, JournalJsonContext.Default.ListJournalEntry));
        File.Move(temp, _path, overwrite: true);
    }
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(List<JournalEntry>))]
internal sealed partial class JournalJsonContext : JsonSerializerContext;
