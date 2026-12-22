using System.Text.RegularExpressions;

namespace SenseBridge.Logging;

/// <summary>
/// Hides personal data in text that leaves the app's memory: logs, diagnostics, UI in privacy mode (SPEC §3.6, §11).
/// <list type="bullet">
/// <item>MAC addresses → <c>XX:XX:XX:XX:F7:84</c> (last two bytes kept so two controllers can still be told apart)</item>
/// <item><c>C:\Users\name\…</c> and <c>\Device\HarddiskVolume3\Users\name\…</c> → <c>%USERPROFILE%\…</c></item>
/// <item>Windows user name and computer name → <c>&lt;user&gt;</c>, <c>&lt;pc&gt;</c></item>
/// <item>Registered secrets (e.g. controller serial numbers) → <c>&lt;serial&gt;</c></item>
/// </list>
/// </summary>
public sealed partial class PrivacyMasker
{
    private readonly string? _userName;
    private readonly string? _machineName;
    private readonly HashSet<string> _secrets = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _lock = new();

    public PrivacyMasker(string? userName, string? machineName)
    {
        // Very short names would match inside ordinary words; skip them.
        _userName = userName is { Length: >= 3 } ? userName : null;
        _machineName = machineName is { Length: >= 3 } ? machineName : null;
    }

    /// <summary>Masker for the current Windows user and computer.</summary>
    public static PrivacyMasker Default { get; } = new(Environment.UserName, Environment.MachineName);

    /// <summary>When false, <see cref="Mask"/> returns text unchanged (user turned privacy mode off).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Adds a value that must never appear in output, such as a serial number.</summary>
    public void RegisterSecret(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length < 4) return;
        lock (_lock) _secrets.Add(value);
    }

    public string Mask(string text)
    {
        if (!Enabled || string.IsNullOrEmpty(text)) return text;

        text = MacRegex().Replace(text, m =>
        {
            var sep = m.Value[2];
            return $"XX{sep}XX{sep}XX{sep}XX{sep}{m.Value[12..]}";
        });
        text = UserProfileRegex().Replace(text, "%USERPROFILE%");

        string[] secrets;
        lock (_lock) secrets = [.. _secrets];
        foreach (var s in secrets)
            text = text.Replace(s, "<serial>", StringComparison.OrdinalIgnoreCase);

        if (_userName is not null) text = ReplaceWord(text, _userName, "<user>");
        if (_machineName is not null) text = ReplaceWord(text, _machineName, "<pc>");
        return text;
    }

    private static string ReplaceWord(string text, string word, string replacement) =>
        Regex.Replace(text, $@"(?<![\p{{L}}\p{{N}}_]){Regex.Escape(word)}(?![\p{{L}}\p{{N}}_])", replacement,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));

    // Six hex pairs with ':' or '-' (one separator style per address).
    [GeneratedRegex(@"\b[0-9A-Fa-f]{2}([:-])[0-9A-Fa-f]{2}(\1[0-9A-Fa-f]{2}){4}\b")]
    private static partial Regex MacRegex();

    // Drive letter or kernel volume path (journal entries, process images), Users folder, one path segment (the
    // profile name, may contain spaces); both slash styles. Over-masking a few trailing words is preferred to leaking
    // part of a name.
    [GeneratedRegex(@"(?:[A-Za-z]:|\\Device\\HarddiskVolume\d+)[\\/]+Users[\\/]+[^\\/\r\n""'<>|]+", RegexOptions.IgnoreCase)]
    private static partial Regex UserProfileRegex();
}
