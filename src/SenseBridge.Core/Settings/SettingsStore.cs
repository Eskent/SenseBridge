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

    /// <summary>Upgrades <paramref name="doc"/> in place to <see cref="AppSettings.CurrentSchemaVersion"/>.</summary>
    public static void Upgrade(JsonObject doc, IReadOnlyDictionary<int, Action<JsonObject>>? steps = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        steps ??= Steps;
        var version = doc["schemaVersion"]?.GetValue<int>() ?? 0;
        if (version > AppSettings.CurrentSchemaVersion)
            throw new InvalidDataException($"Settings were written by a newer SenseBridge (schema {version}).");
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

/// <summary>
/// Loads and saves <see cref="AppSettings"/> safely:
/// atomic replace (temp file + <see cref="File.Replace(string, string, string?)"/>), 5 rolling backups,
/// migrations, and recovery from a corrupt file (newest readable backup, else defaults).
/// </summary>
public sealed class SettingsStore
{
    public const int BackupCount = 5;
    private const string FileName = "settings.json";

    private readonly Lock _lock = new();

    public SettingsStore(string directory)
    {
        Directory = directory;
        System.IO.Directory.CreateDirectory(directory);
    }

    /// <summary>Default location: %APPDATA%\SenseBridge.</summary>
    public static string DefaultDirectory => AppPaths.SettingsDirectory;

    public string Directory { get; }
    public string FilePath => Path.Combine(Directory, FileName);
    public string ProfilesDirectory => Path.Combine(Directory, "profiles");

    public AppSettings Current { get; private set; } = new();

    public event Action<AppSettings>? Changed;

    public string BackupPath(int n) => Path.Combine(Directory, $"{FileName}.bak{n}");

    public AppSettings Load()
    {
        lock (_lock)
        {
            System.IO.Directory.CreateDirectory(ProfilesDirectory);
            if (!File.Exists(FilePath))
            {
                Current = new AppSettings();
                return Current;
            }

            if (TryRead(FilePath, out var settings, out var error))
            {
                Current = settings;
                return Current;
            }

            Log.Warning("Settings file is unreadable ({Error}); trying backups", error);
            var corrupt = Path.Combine(Directory, $"{FileName}.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}");
            File.Move(FilePath, corrupt, overwrite: true);

            for (var i = 1; i <= BackupCount; i++)
            {
                if (File.Exists(BackupPath(i)) && TryRead(BackupPath(i), out settings, out _))
                {
                    Log.Information("Settings restored from backup {N}", i);
                    Current = settings;
                    SaveLocked(Current);
                    return Current;
                }
            }

            Log.Warning("No readable settings backup; using defaults");
            Current = new AppSettings();
            return Current;
        }
    }

    public void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (_lock)
        {
            SaveLocked(settings with { SchemaVersion = AppSettings.CurrentSchemaVersion });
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
        var temp = FilePath + ".tmp";
        File.WriteAllText(temp, json);
        using (var fs = new FileStream(temp, FileMode.Open, FileAccess.Read)) fs.Flush(flushToDisk: true);

        if (File.Exists(FilePath))
        {
            // Rotate .bak1 … .bak5, then let File.Replace move the current file to .bak1 atomically.
            if (File.Exists(BackupPath(BackupCount))) File.Delete(BackupPath(BackupCount));
            for (var i = BackupCount - 1; i >= 1; i--)
            {
                if (File.Exists(BackupPath(i))) File.Move(BackupPath(i), BackupPath(i + 1));
            }
            File.Replace(temp, FilePath, BackupPath(1), ignoreMetadataErrors: true);
        }
        else
        {
            File.Move(temp, FilePath);
        }
    }

    private static bool TryRead(string path, out AppSettings settings, out string? error)
    {
        settings = new AppSettings();
        error = null;
        try
        {
            if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject doc)
            {
                error = "not a JSON object";
                return false;
            }
            SettingsMigrations.Upgrade(doc);
            settings = doc.Deserialize(SettingsJsonContext.Default.AppSettings) ?? new AppSettings();
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or InvalidOperationException or IOException)
        {
            error = ex.Message;
            return false;
        }
    }
}
