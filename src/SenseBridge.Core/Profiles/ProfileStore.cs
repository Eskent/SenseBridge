using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using SenseBridge.Settings;
using Serilog;

namespace SenseBridge.Profiles;

/// <summary>Upgrade steps for profile JSON, like <see cref="SettingsMigrations"/>: step N turns version N into N+1.</summary>
public static class ProfileMigrations
{
    public static IReadOnlyDictionary<int, Action<JsonObject>> Steps { get; } = new Dictionary<int, Action<JsonObject>>
    {
        // Version 0: hand-written files without schemaVersion; nothing to rename yet.
        [0] = _ => { },
    };

    public static void Upgrade(JsonObject doc, IReadOnlyDictionary<int, Action<JsonObject>>? steps = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        steps ??= Steps;
        var version = SettingsMigrations.SchemaVersionOf(doc);
        if (version > Profile.CurrentSchemaVersion)
            throw new NewerSchemaException($"The profile was written by a newer SenseBridge (schema {version}).");
        while (version < Profile.CurrentSchemaVersion)
        {
            if (!steps.TryGetValue(version, out var step))
                throw new InvalidDataException($"No profile migration from schema {version}.");
            step(doc);
            version++;
            doc["schemaVersion"] = version;
        }
    }
}

/// <summary>Profile JSON in and out, with migrations.</summary>
public static class ProfileJson
{
    /// <summary>
    /// Reads a profile. Whatever the text holds, the only failure is <see cref="InvalidDataException"/>
    /// (with a <see cref="NewerSchemaException"/> inside for a file from a newer SenseBridge).
    /// </summary>
    public static Profile Parse(string json)
    {
        try
        {
            if (JsonNode.Parse(json) is not JsonObject doc) throw new InvalidDataException("A profile must be a JSON object.");
            ProfileMigrations.Upgrade(doc);
            var profile = doc.Deserialize(ProfileJsonContext.Default.Profile) ?? throw new InvalidDataException("Empty profile.");
            return Normalize(profile);
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Bad JSON, wrong types, repeated keys: all the same to the caller.
            throw new InvalidDataException(ex.Message, ex);
        }
    }

    /// <summary>Hand-edited files can hold nulls where the code expects a value: they get the defaults.</summary>
    public static Profile Normalize(Profile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        profile.Name ??= "";
        profile.Tags = [.. (profile.Tags ?? []).Where(t => t is not null)];
        profile.Games = [.. (profile.Games ?? []).Where(g => !string.IsNullOrWhiteSpace(g))];
        profile.Lighting = LightingNormalizer.Normalize(profile.Lighting ?? new LightingSettings());
        profile.Haptics ??= new Haptics.HapticsSettings();
        profile.AdaptiveTriggers ??= new AdaptiveTriggerSettings();
        NormalizeEffect(profile.AdaptiveTriggers.L2);
        NormalizeEffect(profile.AdaptiveTriggers.R2);
        profile.Buttons = WithoutNulls(profile.Buttons);
        profile.LeftStick ??= new StickMapping();
        profile.RightStick ??= new StickMapping();
        profile.LeftTrigger ??= new TriggerMapping();
        profile.RightTrigger ??= new TriggerMapping();
        profile.Gyro ??= new GyroMapping();
        profile.Gyro.Button ??= new GyroMapping().Button;
        profile.Touchpad ??= new TouchpadMapping();
        profile.Touchpad.Zones = WithoutNulls(profile.Touchpad.Zones);
        // One macro per id, the first: what the window shows before an import is confirmed is what runs after it.
        var ids = new HashSet<string>(StringComparer.Ordinal);
        profile.Macros = [.. (profile.Macros ?? []).Where(m => m is not null && (string.IsNullOrEmpty(m.Id) || ids.Add(m.Id)))];
        foreach (var macro in profile.Macros)
        {
            macro.Id ??= "";
            macro.Name ??= "";
            macro.Steps = [.. (macro.Steps ?? []).Where(step => step is not null &&
                !(step.Kind is MacroStepKind.KeyDown or MacroStepKind.KeyUp && string.IsNullOrWhiteSpace(step.Key)))];
        }
        return profile;

        static void NormalizeEffect(TriggerEffectSettings? effect)
        {
            if (effect is null) return;
            effect.Mode ??= "off";
            effect.Values ??= [];
        }

        static Dictionary<string, ButtonMapping> WithoutNulls(Dictionary<string, ButtonMapping>? map) =>
            (map ?? []).Where(kv => kv.Value is not null).ToDictionary(kv => kv.Key, kv => WithoutBlankKeys(kv.Value));

        static ButtonMapping WithoutBlankKeys(ButtonMapping mapping)
        {
            if (mapping.Keys is not null) mapping.Keys = [.. mapping.Keys.Where(k => !string.IsNullOrWhiteSpace(k))];
            return mapping;
        }
    }

    /// <summary>Names stay readable in the file, Ukrainian ones too, instead of escape sequences.</summary>
    public static string Write(Profile profile)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            JsonSerializer.Serialize(writer, profile with { SchemaVersion = Profile.CurrentSchemaVersion }, ProfileJsonContext.Default.Profile);
        return Encoding.UTF8.GetString(stream.ToArray());
    }
}

/// <summary>What the host remembers about profiles: the one the user chose, and when each was last used.</summary>
public sealed record ProfileState
{
    /// <summary>The profile chosen in the window or with a controller button; game profiles take over while a game runs.</summary>
    public string Active { get; set; } = Profile.DefaultId;

    public Dictionary<string, DateTimeOffset> LastUsed { get; set; } = [];
}

/// <summary>
/// Profile files (SPEC §6: one file per profile, schemaVersion, migrations, atomic writes). The window writes
/// profiles; the host reads them and writes only <see cref="StatePath"/>. A write goes to a temporary file first and
/// replaces the old one in one step, keeping it as <c>.bak</c>, so a reader never sees half a file.
/// </summary>
public sealed class ProfileStore
{
    private const string Extension = ".json";

    public ProfileStore(string directory)
    {
        Directory = directory;
        System.IO.Directory.CreateDirectory(directory);
    }

    public string Directory { get; }

    /// <summary>Host-owned state, beside the profiles folder so it is never taken for a profile.</summary>
    public string StatePath => Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Directory))!, "profiles-state.json");

    public string PathOf(string id) => Path.Combine(Directory, id + Extension);

    /// <summary>Ids are file names: lower-case letters, digits and dashes.</summary>
    public static bool IsValidId(string? id) =>
        id is { Length: > 0 and <= 40 } && id.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-');

    public bool Exists(string id) => IsValidId(id) && File.Exists(PathOf(id));

    /// <summary>Profile files the last <see cref="LoadAll"/> skipped (broken or from a newer version), by id. They are left as they are.</summary>
    public IReadOnlyList<string> Unreadable { get; private set; } = [];

    /// <summary>Every readable profile, default first. Unreadable files are logged and skipped, never changed or deleted.</summary>
    public IReadOnlyList<(string Id, Profile Profile)> LoadAll()
    {
        var result = new List<(string, Profile)>();
        var unreadable = new List<string>();
        IEnumerable<string> files;
        try
        {
            files = [.. System.IO.Directory.EnumerateFiles(Directory, "*" + Extension)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning("Profiles folder is unreadable: {Error}", ex.Message);
            files = [];
        }
        foreach (var file in files)
        {
            var id = Path.GetFileNameWithoutExtension(file);
            if (!IsValidId(id)) continue;
            if (TryLoad(id, out var profile)) result.Add((id, profile));
            else unreadable.Add(id);
        }
        Unreadable = unreadable;
        result.Sort((a, b) => a.Item1 == Profile.DefaultId ? -1 : b.Item1 == Profile.DefaultId ? 1 : string.CompareOrdinal(a.Item1, b.Item1));
        return result;
    }

    public bool TryLoad(string id, out Profile profile)
    {
        profile = new Profile();
        if (!IsValidId(id)) return false;
        try
        {
            profile = ProfileJson.Parse(AtomicFile.ReadAllText(PathOf(id)));
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Warning("Profile {Id} is unreadable: {Error}", id, ex.Message);
            return false;
        }
    }

    public void Save(string id, Profile profile)
    {
        if (!IsValidId(id)) throw new ArgumentException($"'{id}' is not a profile id.", nameof(id));
        ArgumentNullException.ThrowIfNull(profile);
        WriteAtomic(PathOf(id), ProfileJson.Write(profile));
    }

    /// <summary>Deletes a profile file (its backup stays). The default profile cannot be deleted, only reset.</summary>
    public bool Delete(string id)
    {
        if (id == Profile.DefaultId || !Exists(id)) return false;
        File.Delete(PathOf(id));
        return true;
    }

    /// <summary>A new id that no file uses yet.</summary>
    public string NewId()
    {
        while (true)
        {
            var id = "p-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
            if (!File.Exists(PathOf(id))) return id;
        }
    }

    /// <summary>
    /// Creates the default profile when it is missing. Its lighting comes from settings schema 1, which kept lighting
    /// for all controllers before profiles existed. Both processes call this at start; the first one wins.
    /// </summary>
    public void EnsureDefault(LightingSettings? legacyLighting)
    {
        var path = PathOf(Profile.DefaultId);
        if (File.Exists(path)) return;
        var json = ProfileJson.Write(new Profile { Lighting = legacyLighting ?? new LightingSettings() });
        try
        {
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var writer = new StreamWriter(stream);
            writer.Write(json);
        }
        catch (IOException) when (File.Exists(path))
        {
            // The other process created it first.
        }
    }

    /// <summary>
    /// Reads a profile file from anywhere (at most <see cref="ProfileSafety.MaxImportBytes"/>) and saves it under a new
    /// id, unconfirmed (<see cref="Profile.Unconfirmed"/>). Returns the id. Fails only with <see cref="InvalidDataException"/>,
    /// <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/>.
    /// </summary>
    public string Import(string path)
    {
        string text;
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length > ProfileSafety.MaxImportBytes)
                throw new InvalidDataException($"A profile file is at most {ProfileSafety.MaxImportBytes >> 20} MB.");
            using var reader = new StreamReader(file);
            text = reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            throw new InvalidDataException(ex.Message, ex);
        }
        var profile = ProfileJson.Parse(text);
        if (string.IsNullOrWhiteSpace(profile.Name)) profile.Name = Path.GetFileNameWithoutExtension(path);
        profile.Unconfirmed = true;
        var id = NewId();
        Save(id, profile);
        return id;
    }

    public void Export(string id, string path)
    {
        if (!TryLoad(id, out var profile)) throw new FileNotFoundException($"Profile {id} is missing or unreadable.");
        File.WriteAllText(path, ProfileJson.Write(profile));
    }

    public ProfileState LoadState()
    {
        try
        {
            if (!File.Exists(StatePath)) return new ProfileState();
            var state = JsonSerializer.Deserialize(AtomicFile.ReadAllText(StatePath), ProfileJsonContext.Default.ProfileState) ?? new ProfileState();
            state.Active = IsValidId(state.Active) ? state.Active : Profile.DefaultId;
            state.LastUsed ??= [];
            return state;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Warning("Profile state is unreadable: {Error}", ex.Message);
            return new ProfileState();
        }
    }

    public void SaveState(ProfileState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        WriteAtomic(StatePath, JsonSerializer.Serialize(state, ProfileJsonContext.Default.ProfileState));
    }

    private static void WriteAtomic(string path, string text) => AtomicFile.WriteAllText(path, text, path + ".bak");
}
