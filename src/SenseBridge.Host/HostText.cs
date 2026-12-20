using System.Globalization;
using System.Resources;

namespace SenseBridge.Host;

/// <summary>
/// Tray text in the interface language (SPEC §8.9): English, or Ukrainian when chosen in Settings or used by Windows.
/// Strings live in <c>Localization/HostStrings.resx</c> and <c>HostStrings.uk.resx</c>.
/// </summary>
internal static class HostText
{
    private static readonly ResourceManager Resources = new("SenseBridge.Host.Localization.HostStrings", typeof(HostText).Assembly);
    private static CultureInfo _culture = CultureInfo.GetCultureInfo("en");

    /// <summary>"system", "en" or "uk", as stored in settings.json.</summary>
    public static void SetLanguage(string? code)
    {
        var windowsUkrainian = CultureInfo.InstalledUICulture.TwoLetterISOLanguageName == "uk" ||
                               CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "uk";
        _culture = CultureInfo.GetCultureInfo(code switch
        {
            "uk" => "uk",
            "en" => "en",
            _ => windowsUkrainian ? "uk" : "en",
        });
    }

    public static string T(string key) => Resources.GetString(key, _culture) ?? key;

    public static string F(string key, params object?[] args) => string.Format(_culture, T(key), args);
}
