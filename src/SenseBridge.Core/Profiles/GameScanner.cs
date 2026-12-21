using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using Serilog;

namespace SenseBridge.Profiles;

/// <summary>A game found on this PC: its name, the store, and the folder it is installed in.</summary>
public sealed record InstalledGame(string Name, string Store, string Folder);

/// <summary>
/// Finds installed games by reading what the stores themselves keep (SPEC §10.7), never by scanning disks and never
/// over the network: Steam's <c>libraryfolders.vdf</c> and app manifests, Epic's launcher manifests, GOG's registry
/// keys. A game's folder becomes the profile's game entry, so any exe inside it switches the profile.
/// </summary>
[SupportedOSPlatform("windows")]
public static class GameScanner
{
    /// <summary>Steamworks Common Redistributables: installed with many games, not a game.</summary>
    private const string SteamRedistributables = "228980";

    public static IReadOnlyList<InstalledGame> Scan()
    {
        var games = new List<InstalledGame>();
        Try("Steam", () => games.AddRange(Steam()));
        Try("Epic", () => games.AddRange(Epic()));
        Try("GOG", () => games.AddRange(Gog()));
        return [.. games
            .Where(g => Directory.Exists(g.Folder))
            .DistinctBy(g => Path.TrimEndingDirectorySeparator(g.Folder).ToUpperInvariant())
            .OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    private static void Try(string store, Action scan)
    {
        try
        {
            scan();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or FormatException
                                       or System.Security.SecurityException or InvalidDataException)
        {
            Log.Warning("{Store} games could not be read: {Error}", store, ex.Message);
        }
    }

    // ── Steam ────────────────────────────────────────────────────────────────

    private static IEnumerable<InstalledGame> Steam()
    {
        var steam = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam")?.GetValue("SteamPath") as string
                    ?? Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Valve\Steam")?.GetValue("InstallPath") as string;
        if (string.IsNullOrEmpty(steam)) yield break;
        steam = Path.GetFullPath(steam.Replace('/', '\\'));

        var libraries = new List<string> { steam };
        var vdf = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
        if (File.Exists(vdf)) libraries.AddRange(Vdf.Values(File.ReadAllText(vdf), "path"));

        foreach (var library in libraries.Select(l => Path.GetFullPath(l.Replace('/', '\\'))).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var apps = Path.Combine(library, "steamapps");
            if (!Directory.Exists(apps)) continue;
            foreach (var manifest in Directory.EnumerateFiles(apps, "appmanifest_*.acf"))
            {
                var text = File.ReadAllText(manifest);
                var appId = Vdf.Values(text, "appid").FirstOrDefault();
                var name = Vdf.Values(text, "name").FirstOrDefault();
                var dir = Vdf.Values(text, "installdir").FirstOrDefault();
                if (appId == SteamRedistributables || string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(dir)) continue;
                yield return new InstalledGame(name, "Steam", Path.Combine(apps, "common", dir));
            }
        }
    }

    // ── Epic Games Launcher ──────────────────────────────────────────────────

    private static IEnumerable<InstalledGame> Epic()
    {
        var manifests = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Epic", "EpicGamesLauncher", "Data", "Manifests");
        if (!Directory.Exists(manifests)) yield break;
        foreach (var file in Directory.EnumerateFiles(manifests, "*.item"))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            var root = doc.RootElement;
            if (root.TryGetProperty("bIsIncompleteInstall", out var incomplete) && incomplete.ValueKind == JsonValueKind.True) continue;
            if (root.TryGetProperty("AppCategories", out var categories) && categories.ValueKind == JsonValueKind.Array &&
                !categories.EnumerateArray().Any(c => c.GetString() == "games"))
                continue;
            var name = root.TryGetProperty("DisplayName", out var n) ? n.GetString() : null;
            var folder = root.TryGetProperty("InstallLocation", out var l) ? l.GetString() : null;
            if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(folder)) yield return new InstalledGame(name, "Epic", folder);
        }
    }

    // ── GOG ──────────────────────────────────────────────────────────────────

    private static IEnumerable<InstalledGame> Gog()
    {
        using var games = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\GOG.com\Games");
        if (games is null) yield break;
        foreach (var id in games.GetSubKeyNames())
        {
            using var game = games.OpenSubKey(id);
            var name = game?.GetValue("gameName") as string;
            var folder = game?.GetValue("path") as string;
            if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(folder)) yield return new InstalledGame(name, "GOG", folder);
        }
    }
}

/// <summary>Just enough of Valve's KeyValues text format to read library folders and app manifests.</summary>
internal static class Vdf
{
    /// <summary>Every value whose key is <paramref name="key"/> (case-insensitive), at any depth, in file order.</summary>
    public static IEnumerable<string> Values(string text, string key)
    {
        string? pendingKey = null;
        foreach (var token in Tokens(text))
        {
            if (token is "{" or "}")
            {
                pendingKey = null;
                continue;
            }
            if (pendingKey is null)
            {
                pendingKey = token;
                continue;
            }
            if (string.Equals(pendingKey, key, StringComparison.OrdinalIgnoreCase)) yield return token;
            pendingKey = null;
        }
    }

    private static IEnumerable<string> Tokens(string text)
    {
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
            }
            else if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
            {
                while (i < text.Length && text[i] != '\n') i++;
            }
            else if (c is '{' or '}')
            {
                i++;
                yield return c.ToString();
            }
            else if (c == '"')
            {
                var sb = new StringBuilder();
                i++;
                while (i < text.Length && text[i] != '"')
                {
                    if (text[i] == '\\' && i + 1 < text.Length)
                    {
                        i++;
                        sb.Append(text[i] switch { 'n' => '\n', 't' => '\t', _ => text[i] });
                    }
                    else sb.Append(text[i]);
                    i++;
                }
                i++;
                yield return sb.ToString();
            }
            else
            {
                var start = i;
                while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] is not ('{' or '}' or '"')) i++;
                yield return text[start..i];
            }
        }
    }
}
