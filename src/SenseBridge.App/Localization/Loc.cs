using System.ComponentModel;
using System.Globalization;
using System.Resources;
using System.Text;
using System.Windows.Data;
using System.Windows.Markup;

namespace SenseBridge.App.Localization;

/// <summary>
/// UI text (SPEC §8.9): English, Ukrainian next to it, picked from Windows unless the user chose one in Settings.
/// Strings live in <c>Localization/Strings.resx</c> (English) and <c>Strings.uk.resx</c>. Switching the language updates
/// every binding at once, no restart. "pseudo" stretches every string by about 40 % to find text that gets cut off.
/// </summary>
public sealed class Loc : INotifyPropertyChanged
{
    /// <summary>Languages the app ships, as stored in settings.json.</summary>
    public static IReadOnlyList<string> Codes { get; } = ["system", "en", "uk"];

    private static readonly ResourceManager Resources = new("SenseBridge.App.Localization.Strings", typeof(Loc).Assembly);

    private CultureInfo _culture = CultureInfo.GetCultureInfo("en");
    private bool _pseudo;

    public static Loc Instance { get; } = new();

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Raised after the language changed, for view models with computed text.</summary>
    public static event Action? Changed;

    public CultureInfo Culture => _culture;

    /// <summary>Text for <paramref name="key"/>; a missing key shows up as ⟦key⟧ instead of failing.</summary>
    public string this[string key]
    {
        get
        {
            var text = Resources.GetString(key, _culture) ?? $"⟦{key}⟧";
            return _pseudo ? Pseudo(text) : text;
        }
    }

    public static string T(string key) => Instance[key];

    public static string F(string key, params object?[] args) => string.Format(Instance._culture, Instance[key], args);

    /// <summary>"system", "en", "uk" or "pseudo". Unknown codes fall back to the system choice.</summary>
    public void SetLanguage(string? code)
    {
        _pseudo = code == "pseudo";
        _culture = CultureInfo.GetCultureInfo(code switch
        {
            "en" or "pseudo" => "en",
            "uk" => "uk",
            _ => FromWindows(),
        });
        CultureInfo.CurrentUICulture = _culture;
        CultureInfo.DefaultThreadCurrentUICulture = _culture;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(Binding.IndexerName));
        Changed?.Invoke();
    }

    /// <summary>Ukrainian when Windows is in Ukrainian; English otherwise.</summary>
    private static string FromWindows() =>
        CultureInfo.InstalledUICulture.TwoLetterISOLanguageName == "uk" || CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "uk"
            ? "uk"
            : "en";

    /// <summary>Accents every letter and pads the string, keeping {0} placeholders intact.</summary>
    private static string Pseudo(string text)
    {
        var sb = new StringBuilder();
        sb.Clear().Append('[');
        var depth = 0;
        foreach (var ch in text)
        {
            if (ch == '{') depth++;
            if (depth > 0)
            {
                sb.Append(ch);
                if (ch == '}') depth--;
                continue;
            }
            sb.Append(ch switch
            {
                'a' => 'á',
                'e' => 'é',
                'i' => 'í',
                'o' => 'ó',
                'u' => 'ú',
                'y' => 'ý',
                'n' => 'ñ',
                'c' => 'ç',
                'A' => 'Á',
                'E' => 'É',
                'I' => 'Í',
                'O' => 'Ó',
                'U' => 'Ú',
                'N' => 'Ñ',
                'C' => 'Ç',
                _ => ch,
            });
        }
        var pad = Math.Max(2, text.Length * 2 / 5);
        return sb.Append(' ').Append('~', pad).Append(']').ToString();
    }
}

/// <summary>Base for items whose text is computed from <see cref="Loc"/>: every binding refreshes when the language changes.</summary>
public abstract class LocalizedObject : CommunityToolkit.Mvvm.ComponentModel.ObservableObject
{
    protected LocalizedObject() => Loc.Changed += () => OnPropertyChanged(string.Empty);
}

/// <summary><c>{l:T Home.Title}</c>: a one-way binding to the localized text, so a language switch updates it live.</summary>
[MarkupExtensionReturnType(typeof(object))]
public sealed class T : MarkupExtension
{
    public T()
    {
    }

    public T(string key) => Key = key;

    [ConstructorArgument("key")]
    public string Key { get; set; } = "";

    public override object ProvideValue(IServiceProvider serviceProvider) =>
        new Binding($"[{Key}]") { Source = Loc.Instance, Mode = BindingMode.OneWay }.ProvideValue(serviceProvider);
}
