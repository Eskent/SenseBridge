using System.Text.Json;
using System.Text.Json.Nodes;
using Serilog;

namespace SenseBridge.Settings;

/// <summary>
/// Ordered upgrade steps for settings JSON. Step N turns a version-N document into version N+1.
/// Steps work on raw JSON so old shapes never need C# types.
/// </summary>
public static class SettingsMigrations
{
    public static IReadOnlyDictionary<int, Action<JsonObject>> Steps { get; } = new Dictionary<int, Action<JsonObject>>
    {
        // Version 0 = files written before schemaVersion existed: nothing to rename yet.
        [0] = _ => { },
    };

    /// <summary>The file's <c>schemaVersion</c> (0 when missing); anything but a whole number makes the file unreadable.</summary>
    public static int SchemaVersionOf(JsonObject doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        var node = doc["schemaVersion"];
        if (node is null) return 0;
        return node is JsonValue value && value.TryGetValue<int>(out var version)
            ? version
            : throw new InvalidDataException("schemaVersion is not a whole number.");
    }

    /// <summary>Upgrades <paramref name="doc"/> in place to <see cref="AppSettings.CurrentSchemaVersion"/>.</summary>
    public static void Upgrade(JsonObject doc, IReadOnlyDictionary<int, Action<JsonObject>>? steps = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        steps ??= Steps;
        var version = SchemaVersionOf(doc);
        if (version > AppSettings.CurrentSchemaVersion)
            throw new NewerSchemaException($"Settings were written by a newer SenseBridge (schema {version}).");
        while (version < AppSettings.CurrentSchemaVersion)
        {
            if (!steps.TryGetValue(version, out var step))
                throw new InvalidDataException($"No settings migration from schema {version}.");
            step(doc);
            version++;
            doc["schemaVersion"] = version;
        }
    }
}

/// <summary>A settings or profile file written by a newer SenseBridge.</summary>
public sealed class NewerSchemaException(string message) : Exception(message);

/// <summary>What went wrong reading settings.json at the last <see cref="SettingsStore.Load"/>.</summary>
public enum SettingsProblem
{
    None = 0,

    /// <summary>The file was broken: a copy is kept, a backup or the defaults are used.</summary>
    Corrupt,

    /// <summary>Another program held the file the whole time: settings live in memory until the next start.</summary>
    Busy,

    /// <summary>A newer SenseBridge wrote the file: it is read as far as possible and never overwritten.</summary>
    Newer,
}

/// <summary>
/// Loads and saves <see cref="AppSettings"/> safely: atomic replace (a flushed temporary file swapped in with
/// <see cref="File.Replace(string, string, string?)"/>), 5 rolling backups, migrations, retries while another program
/// holds the file, and recovery from a broken file (a copy is kept; newest readable backup, else defaults).
/// <see cref="Load"/> never throws: no settings file can keep SenseBridge from starting.
/// </summary>
public sealed class SettingsStore
{
    public const int BackupCount = 5;
    private const string FileName = "settings.json";

    private readonly Lock _lock = new();
    private readonly TimeSpan? _busyWait;

    public SettingsStore(string directory, TimeSpan? busyWait = null)
    {
        Directory = directory;
        _busyWait = busyWait;
        System.IO.Directory.CreateDirectory(directory);
    }

    /// <summary>Default location: %APPDATA%\SenseBridge.</summary>
    public static string DefaultDirectory => AppPaths.SettingsDirectory;

    public string Directory { get; }
    public string FilePath => Path.Combine(Directory, FileName);
    public string ProfilesDirectory => Path.Combine(Directory, "profiles");

    public AppSettings Current { get; private set; } = new();

    /// <summary>What went wrong at the last <see cref="Load"/>, for a message in the window.</summary>
    public SettingsProblem Problem { get; private set; }

    /// <summary>With <see cref="SettingsProblem.Corrupt"/>: the copy of the broken file.</summary>
    public string? CorruptCopy { get; private set; }

    /// <summary>With <see cref="SettingsProblem.Corrupt"/>: the backup that was restored (1–5), or 0 for the defaults.</summary>
    public int RestoredBackup { get; private set; }

    /// <summary>Saves stay in memory: the file belongs to a newer version or could not be read.</summary>
    public bool ReadOnly { get; private set; }

    public event Action<AppSettings>? Changed;

    public string BackupPath(int n) => Path.Combine(Directory, $"{FileName}.bak{n}");

    public AppSettings Load()
    {
        lock (_lock)
        {
            Problem = SettingsProblem.None;
            CorruptCopy = null;
            RestoredBackup = 0;
            ReadOnly = false;
            try
            {
                System.IO.Directory.CreateDirectory(ProfilesDirectory);
                Current = LoadLocked();
            }
            catch (Exception ex)
            {
                // Nothing here may stop the app: run on defaults and leave the files alone.
                Log.Error(ex, "Settings could not be loaded; using defaults for this run");
                Problem = SettingsProblem.Busy;
                ReadOnly = true;
                Current = new AppSettings();
            }
            return Current;
        }
    }

    private AppSettings LoadLocked()
    {
        if (!File.Exists(FilePath)) return new AppSettings();

        switch (TryRead(FilePath, out var settings, out var error))
        {
            case ReadResult.Ok:
                return settings;
            case ReadResult.Newer:
                Log.Warning("Settings were written by a newer SenseBridge; reading what this version knows and leaving the file as it is");
                Problem = SettingsProblem.Newer;
                ReadOnly = true;
                return settings;
            case ReadResult.Busy:
                Log.Warning("Settings file is held by another program ({Error}); changes stay in memory this run", error);
                Problem = SettingsProblem.Busy;
                ReadOnly = true;
                return NewestBackup(out _) ?? new AppSettings();
        }

        Log.Warning("Settings file is unreadable ({Error}); keeping a copy and trying backups", error);
        Problem = SettingsProblem.Corrupt;
        var copy = Path.Combine(Directory, $"{FileName}.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}");
        CorruptCopy = copy;
        AtomicFile.Retry(() =>
        {
            File.Move(FilePath, copy, overwrite: true);
            return 0;
        }, _busyWait);

        if (NewestBackup(out var n) is { } restored)
        {
            Log.Information("Settings restored from backup {N}", n);
            RestoredBackup = n;
            SaveLocked(restored);
            return restored;
        }
        Log.Warning("No readable settings backup; using defaults");
        return new AppSettings();
    }

    private AppSettings? NewestBackup(out int number)
    {
        for (var i = 1; i <= BackupCount; i++)
        {
            if (File.Exists(BackupPath(i)) && TryRead(BackupPath(i), out var settings, out _) == ReadResult.Ok)
            {
                number = i;
                return settings;
            }
        }
        number = 0;
        return null;
    }

    public void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (_lock)
        {
            if (ReadOnly) Log.Information("Settings changed in memory only (the file is read-only this run)");
            else SaveLocked(settings with { SchemaVersion = AppSettings.CurrentSchemaVersion });
            Current = settings;
        }
        Changed?.Invoke(settings);
    }

    public void Update(Func<AppSettings, AppSettings> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        Save(change(Current));
    }

    private void SaveLocked(AppSettings settings)
    {
        var json = JsonSerializer.Serialize(settings, SettingsJsonContext.Default.AppSettings);
        if (File.Exists(FilePath))
        {
            // Rotate .bak1 … .bak5; the replace then moves the current file to .bak1 in the same step.
            AtomicFile.Retry(() =>
            {
                if (File.Exists(BackupPath(BackupCount))) File.Delete(BackupPath(BackupCount));
                for (var i = BackupCount - 1; i >= 1; i--)
                {
                    if (File.Exists(BackupPath(i))) File.Move(BackupPath(i), BackupPath(i + 1), overwrite: true);
                }
                return 0;
            }, _busyWait);
            AtomicFile.WriteAllText(FilePath, json, BackupPath(1), _busyWait);
        }
        else
        {
            AtomicFile.WriteAllText(FilePath, json, busyWait: _busyWait);
        }
    }

    private enum ReadResult
    {
        Ok,
        Corrupt,
        Busy,
        Newer,
    }

    private ReadResult TryRead(string path, out AppSettings settings, out string? error)
    {
        settings = new AppSettings();
        error = null;
        string text;
        try
        {
            text = AtomicFile.ReadAllText(path, _busyWait);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return AtomicFile.IsBusy(ex) ? ReadResult.Busy : ReadResult.Corrupt;
        }

        JsonObject? doc = null;
        try
        {
            doc = JsonNode.Parse(text) as JsonObject;
            if (doc is null)
            {
                error = "not a JSON object";
                return ReadResult.Corrupt;
            }
            SettingsMigrations.Upgrade(doc);
            settings = Normalize(doc.Deserialize(SettingsJsonContext.Default.AppSettings));
            return ReadResult.Ok;
        }
        catch (NewerSchemaException)
        {
            // What this version knows of a newer file; sections it does not know are ignored.
            try
            {
                settings = Normalize(doc!.Deserialize(SettingsJsonContext.Default.AppSettings));
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "A newer settings file could not be read at all; using defaults");
                settings = new AppSettings();
            }
            return ReadResult.Newer;
        }
        catch (Exception ex)
        {
            // Wrong types, repeated keys, bad JSON: whatever the file holds, it only counts as broken.
            error = ex.Message;
            return ReadResult.Corrupt;
        }
    }

    /// <summary>Hand-edited files can hold nulls where the code expects a value: those sections get their defaults.</summary>
    /// <summary>
    /// Settings from text (a backup), migrated and normalized. Fails only with <see cref="InvalidDataException"/>, with a
    /// <see cref="NewerSchemaException"/> inside for settings from a newer SenseBridge.
    /// </summary>
    public static AppSettings Parse(string json)
    {
        try
        {
            if (JsonNode.Parse(json) is not JsonObject doc) throw new InvalidDataException("Settings must be a JSON object.");
            SettingsMigrations.Upgrade(doc);
            return Normalize(doc.Deserialize(SettingsJsonContext.Default.AppSettings));
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new InvalidDataException(ex.Message, ex);
        }
    }

    /// <summary>The settings as their file holds them.</summary>
    public static string Write(AppSettings settings) =>
        JsonSerializer.Serialize(settings with { SchemaVersion = AppSettings.CurrentSchemaVersion }, SettingsJsonContext.Default.AppSettings);

    public static AppSettings Normalize(AppSettings? settings)
    {
        var s = settings ?? new AppSettings();
        var defaults = new AppSettings();
        s.Language ??= defaults.Language;
        s.General ??= new GeneralSettings();
        s.Appearance ??= new AppearanceSettings();
        s.Appearance.BodyColor ??= defaults.Appearance.BodyColor;
        s.Privacy ??= new PrivacySettings();
        s.Developer ??= new DeveloperSettings();
        s.Updates ??= new UpdateSettings();
        s.Sound ??= new SoundSettings();
        s.Notifications ??= new NotificationSettings();
        if (s.Lighting is not null) LightingNormalizer.Normalize(s.Lighting);
        return s;
    }
}

/// <summary>Fills nulls in hand-edited lighting with the defaults.</summary>
public static class LightingNormalizer
{
    public static LightingSettings Normalize(LightingSettings lighting)
    {
        ArgumentNullException.ThrowIfNull(lighting);
        var defaults = new LightingSettings();
        lighting.Scene ??= defaults.Scene;
        var colors = lighting.Colors?.Where(c => c is not null).ToList();
        lighting.Colors = colors is { Count: > 0 } ? colors : defaults.Colors;
        return lighting;
    }
}
