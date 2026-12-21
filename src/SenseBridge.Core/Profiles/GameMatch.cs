namespace SenseBridge.Profiles;

/// <summary>
/// Which profile a running program belongs to (SPEC §10.7 auto-profile). A profile lists exe names, exe paths or
/// install folders. The most specific entry wins: an exact path, then the deepest folder, then a bare exe name.
/// </summary>
public static class GameMatch
{
    public static string? Find(IEnumerable<(string Id, Profile Profile)> profiles, string? exePath)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        if (string.IsNullOrEmpty(exePath)) return null;
        var full = Normalize(exePath);
        var name = Path.GetFileName(full);

        string? best = null;
        var bestScore = 0;
        foreach (var (id, profile) in profiles)
        {
            foreach (var entry in profile.Games)
            {
                var score = Score(entry, full, name);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = id;
                }
            }
        }
        return best;
    }

    /// <summary>0 = no match; a bare name scores 1, a folder 2 + its length, an exact path the most.</summary>
    internal static int Score(string? entry, string exePath, string exeName)
    {
        if (string.IsNullOrWhiteSpace(entry)) return 0;
        var e = entry.Trim();
        if (e.IndexOfAny(['\\', '/']) < 0) return string.Equals(e, exeName, StringComparison.OrdinalIgnoreCase) ? 1 : 0;

        e = Normalize(e);
        if (string.Equals(e, exePath, StringComparison.OrdinalIgnoreCase)) return int.MaxValue;
        var folder = Path.TrimEndingDirectorySeparator(e) + Path.DirectorySeparatorChar;
        return exePath.StartsWith(folder, StringComparison.OrdinalIgnoreCase) ? 2 + folder.Length : 0;
    }

    private static string Normalize(string path)
    {
        try
        {
            return Path.GetFullPath(path.Replace('/', '\\'));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }
    }
}
