using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;

namespace SenseBridge.Diagnostics;

/// <summary>A release on GitHub: its version (without the "v") and its page.</summary>
public sealed record ReleaseInfo(string Version, string Page);

/// <summary>
/// The update check (SPEC §3.6): off by default; when on, it asks GitHub's public API once a day for the releases and
/// only says that a newer one is out, with a button to its page. Nothing is downloaded or installed, and nothing but
/// the request itself (with "SenseBridge/version" as its user agent) leaves the PC.
/// </summary>
public static class UpdateCheck
{
    public const string ReleasesApi = "https://api.github.com/repos/Eskent/SenseBridge/releases?per_page=10";
    public const string ReleasesPage = "https://github.com/Eskent/SenseBridge/releases/";
    public static readonly TimeSpan Interval = TimeSpan.FromDays(1);

    /// <summary>The newest release newer than <paramref name="current"/>, or null. Never throws; a failure is just no news.</summary>
    public static async Task<ReleaseInfo?> NewerThanAsync(string current, CancellationToken cancel = default)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("SenseBridge", Clean(current)));
            http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            var json = await http.GetStringAsync(new Uri(ReleasesApi), cancel).ConfigureAwait(false);
            return Newest(json, current);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            Serilog.Log.Information("Update check: no answer ({Error})", ex.Message);
            return null;
        }
    }

    /// <summary>
    /// From GitHub's release list: the newest published release newer than <paramref name="current"/>. Previews count
    /// only while the running version is a preview itself. A page outside SenseBridge's releases is never offered.
    /// </summary>
    public static ReleaseInfo? Newest(string json, string current)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
        var running = Parse(current);
        if (running is null) return null;
        var wantPreviews = running.Value.Preview is not null;
        ReleaseInfo? best = null;
        (Version Core, string? Preview)? bestVersion = null;
        foreach (var release in doc.RootElement.EnumerateArray())
        {
            if (release.TryGetProperty("draft", out var draft) && draft.GetBoolean()) continue;
            if (!release.TryGetProperty("tag_name", out var tag) || !release.TryGetProperty("html_url", out var url)) continue;
            var page = url.GetString() ?? "";
            if (!page.StartsWith(ReleasesPage, StringComparison.Ordinal)) continue;
            if (Parse(tag.GetString() ?? "") is not { } version) continue;
            if (version.Preview is not null && !wantPreviews) continue;
            if (Compare(version, running.Value) <= 0) continue;
            if (bestVersion is not null && Compare(version, bestVersion.Value) <= 0) continue;
            bestVersion = version;
            best = new ReleaseInfo(Clean(tag.GetString()!), page);
        }
        return best;
    }

    /// <summary>"v0.1.0-preview.4" or "0.1.0-preview.4+abc" → (0.1.0, "preview.4"); null when it is not a version.</summary>
    public static (Version Core, string? Preview)? Parse(string text)
    {
        var s = Clean(text);
        var dash = s.IndexOf('-', StringComparison.Ordinal);
        var core = dash < 0 ? s : s[..dash];
        var preview = dash < 0 ? null : s[(dash + 1)..];
        return Version.TryParse(core, out var v) ? (v, preview) : null;
    }

    /// <summary>Semantic order: the core first, then a release above its previews, previews by their dotted parts.</summary>
    public static int Compare((Version Core, string? Preview) a, (Version Core, string? Preview) b)
    {
        var c = a.Core.CompareTo(b.Core);
        if (c != 0) return c;
        if (a.Preview is null || b.Preview is null) return (a.Preview is null ? 1 : 0) - (b.Preview is null ? 1 : 0);
        var x = a.Preview.Split('.');
        var y = b.Preview.Split('.');
        for (var i = 0; i < Math.Min(x.Length, y.Length); i++)
        {
            var nx = int.TryParse(x[i], NumberStyles.None, CultureInfo.InvariantCulture, out var ix);
            var ny = int.TryParse(y[i], NumberStyles.None, CultureInfo.InvariantCulture, out var iy);
            c = nx && ny ? ix.CompareTo(iy) : nx != ny ? (nx ? -1 : 1) : string.CompareOrdinal(x[i], y[i]);
            if (c != 0) return c;
        }
        return x.Length.CompareTo(y.Length);
    }

    private static string Clean(string text)
    {
        var s = text.Trim().TrimStart('v', 'V');
        var plus = s.IndexOf('+', StringComparison.Ordinal);
        return plus < 0 ? s : s[..plus];
    }
}
