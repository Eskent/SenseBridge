using System.IO.Compression;
using System.Text;
using SenseBridge.Profiles;

namespace SenseBridge.Settings;

/// <summary>What a backup holds, read and checked.</summary>
public sealed record SettingsBackupContent(AppSettings Settings, IReadOnlyList<(string Id, Profile Profile)> Profiles);

/// <summary>
/// Every setting and profile in one .zip, for safety or for another PC (Settings → Backup). Restoring first saves the
/// current setup into the backups folder, keeps this PC's window place, and leaves every profile that presses keys,
/// clicks or switches with games unconfirmed: a backup can come from anyone.
/// </summary>
public static class SettingsBackup
{
    public const string SettingsEntry = "settings.json";
    public const string ProfilesFolder = "profiles/";

    /// <summary>More than any real setup has; a file over these is refused before it is read.</summary>
    private const int MaxEntries = 500;
    private const long MaxEntryBytes = 1024 * 1024, MaxTotalBytes = 32L * 1024 * 1024;

    public static string DefaultFileName() =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"SenseBridge-backup-{DateTime.Now:yyyyMMdd-HHmmss}.zip");

    /// <summary>Writes the backup (a temporary file swapped in once complete).</summary>
    public static void Create(string zipPath, AppSettings settings, IEnumerable<(string Id, Profile Profile)> profiles)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(profiles);
        var temp = zipPath + ".tmp";
        using (var zip = ZipFile.Open(temp, ZipArchiveMode.Create))
        {
            // The window's place belongs to this PC's screens.
            Add(zip, SettingsEntry, SettingsStore.Write(settings with { Window = null }));
            foreach (var (id, profile) in profiles) Add(zip, ProfilesFolder + id + ".json", ProfileJson.Write(profile));
        }
        File.Move(temp, zipPath, overwrite: true);

        static void Add(ZipArchive zip, string name, string text)
        {
            using var writer = new StreamWriter(zip.CreateEntry(name, CompressionLevel.Optimal).Open(), new UTF8Encoding(false));
            writer.Write(text);
        }
    }

    /// <summary>Reads and checks a backup. Fails only with <see cref="InvalidDataException"/> or a file error.</summary>
    public static SettingsBackupContent Read(string zipPath)
    {
        try
        {
            using var zip = ZipFile.OpenRead(zipPath);
            if (zip.Entries.Count > MaxEntries) throw new InvalidDataException("The backup holds too many files.");
            if (zip.Entries.Sum(e => e.Length) > MaxTotalBytes) throw new InvalidDataException("The backup is too large.");
            AppSettings? settings = null;
            var profiles = new List<(string, Profile)>();
            foreach (var entry in zip.Entries)
            {
                if (entry.Length > MaxEntryBytes) throw new InvalidDataException($"{entry.FullName} is too large.");
                if (entry.FullName == SettingsEntry) settings = SettingsStore.Parse(Text(entry));
                else if (entry.FullName.StartsWith(ProfilesFolder, StringComparison.Ordinal) && entry.FullName.EndsWith(".json", StringComparison.Ordinal))
                {
                    var id = entry.FullName[ProfilesFolder.Length..^".json".Length];
                    if (!ProfileStore.IsValidId(id)) throw new InvalidDataException($"{entry.FullName} is not a profile name.");
                    profiles.Add((id, ProfileJson.Parse(Text(entry))));
                }
            }
            return new SettingsBackupContent(settings ?? throw new InvalidDataException("This is not a SenseBridge backup."), profiles);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            throw new InvalidDataException(ex.Message, ex);
        }

        static string Text(ZipArchiveEntry entry)
        {
            using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
            return reader.ReadToEnd();
        }
    }

    /// <summary>
    /// Replaces the settings and profiles with the backup's. The current ones are saved first as
    /// <paramref name="safetyCopy"/>. Returns how many profiles wait for confirmation.
    /// </summary>
    public static int Restore(SettingsBackupContent backup, SettingsStore settings, ProfileStore profiles, string safetyCopy)
    {
        ArgumentNullException.ThrowIfNull(backup);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(profiles);
        Directory.CreateDirectory(Path.GetDirectoryName(safetyCopy)!);
        Create(safetyCopy, settings.Current, profiles.LoadAll());

        settings.Save(backup.Settings with { Window = settings.Current.Window });
        var unconfirmed = 0;
        var keep = backup.Profiles.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var (id, profile) in backup.Profiles)
        {
            // Whatever the file says: keys, mouse, macros and games wait for the user, as with an import.
            profile.Unconfirmed = ProfileSafety.Actions(profile).Count > 0;
            if (profile.Unconfirmed) unconfirmed++;
            profiles.Save(id, profile);
        }
        // The setup is the backup's: profiles it does not have go (they are in the safety copy).
        foreach (var (id, _) in profiles.LoadAll())
            if (!keep.Contains(id)) profiles.Delete(id);
        return unconfirmed;
    }
}
