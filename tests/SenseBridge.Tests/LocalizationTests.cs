using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using SenseBridge.Lighting;
using SenseBridge.Protocol;

namespace SenseBridge.Tests;

/// <summary>
/// UI text (SPEC §8.9). Every key the window or the tray asks for exists in English, each translation has exactly the
/// English keys with the same {n} placeholders, and every string formats. A slip would show ⟦key⟧ or crash
/// string.Format in one language only, so it is checked here instead of by hand.
/// </summary>
public sealed partial class LocalizationTests
{
    private static readonly string Src = Path.Combine(DesignTokenTests.RepoRoot(), "src");

    public static TheoryData<string, string> Translations => new()
    {
        { "SenseBridge.App/Localization/Strings.resx", "SenseBridge.App/Localization/Strings.uk.resx" },
        { "SenseBridge.Host/Localization/HostStrings.resx", "SenseBridge.Host/Localization/HostStrings.uk.resx" },
    };

    [Theory]
    [MemberData(nameof(Translations))]
    public void TranslationMatchesEnglish(string english, string translation)
    {
        var en = Load(english);
        var tr = Load(translation);
        Assert.Empty(en.Keys.Except(tr.Keys));
        Assert.Empty(tr.Keys.Except(en.Keys));

        var failures = new List<string>();
        foreach (var (key, text) in en)
        {
            var other = tr[key];
            if (!Placeholders(text).SequenceEqual(Placeholders(other))) failures.Add($"{key}: placeholders differ");
            if (text.StartsWith(' ') != other.StartsWith(' ') || text.EndsWith(' ') != other.EndsWith(' '))
                failures.Add($"{key}: leading or trailing space differs (it joins the text to its neighbour)");
            if (string.IsNullOrWhiteSpace(other)) failures.Add($"{key}: empty");
        }
        Assert.Empty(failures);
    }

    /// <summary>
    /// The resource compiler treats names case-insensitively: of "Lighting.EFFECT" and "Lighting.Effect" it keeps one
    /// with only a build warning, and the other shows up as ⟦key⟧.
    /// </summary>
    [Theory]
    [InlineData("SenseBridge.App/Localization/Strings.resx")]
    [InlineData("SenseBridge.Host/Localization/HostStrings.resx")]
    public void NoKeysDifferOnlyInCase(string file)
    {
        var clashes = Load(file).Keys.GroupBy(k => k, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1)
            .Select(g => string.Join(" / ", g));
        Assert.Empty(clashes);
    }

    [Theory]
    [InlineData("SenseBridge.App/Localization/Strings.resx")]
    [InlineData("SenseBridge.App/Localization/Strings.uk.resx")]
    [InlineData("SenseBridge.Host/Localization/HostStrings.resx")]
    [InlineData("SenseBridge.Host/Localization/HostStrings.uk.resx")]
    public void EveryStringFormats(string file)
    {
        var args = Enumerable.Repeat<object?>(7, 10).ToArray();
        foreach (var (key, text) in Load(file))
        {
            if (!text.Contains('{') && !text.Contains('}')) continue;
            var ex = Record.Exception(() => string.Format(CultureInfo.InvariantCulture, text, args));
            Assert.True(ex is null, $"{key} does not format: {ex?.Message}");
        }
    }

    /// <summary>Ukrainian text uses only the Ukrainian alphabet: no letter from another Cyrillic alphabet slips in.</summary>
    [Theory]
    [InlineData("SenseBridge.App/Localization/Strings.uk.resx")]
    [InlineData("SenseBridge.Host/Localization/HostStrings.uk.resx")]
    public void UkrainianUsesTheUkrainianAlphabet(string file)
    {
        const string alphabet = "абвгґдеєжзиіїйклмнопрстуфхцчшщьюя";
        var failures = Load(file)
            .SelectMany(p => p.Value.Where(ch => ch is >= 'Ѐ' and <= 'ӿ' && !alphabet.Contains(char.ToLowerInvariant(ch)))
                .Select(ch => $"{p.Key}: '{ch}'"))
            .ToList();
        Assert.Empty(failures);
    }

    [Fact]
    public void EveryKeyTheWindowUsesExists()
    {
        var keys = Load("SenseBridge.App/Localization/Strings.resx").Keys.ToHashSet();
        var used = UsedAppKeys();
        Assert.Empty(used.Where(k => !keys.Contains(k)).Order());
        Assert.Empty(keys.Where(k => !used.Contains(k)).Order());
    }

    [Fact]
    public void EveryKeyTheTrayUsesExists()
    {
        var keys = Load("SenseBridge.Host/Localization/HostStrings.resx").Keys.ToHashSet();
        var used = SourceFiles("SenseBridge.Host", "*.cs")
            .SelectMany(f => HostCall().Matches(File.ReadAllText(f)).Select(m => m.Groups[1].Value))
            .ToHashSet();
        Assert.Empty(used.Where(k => !keys.Contains(k)).Order());
        Assert.Empty(keys.Where(k => !used.Contains(k)).Order());
    }

    /// <summary>Keys in XAML and code, plus the ones built from ids: scenes, effects, LED modes, nav items and so on.</summary>
    private static HashSet<string> UsedAppKeys()
    {
        var used = new HashSet<string>();
        foreach (var file in SourceFiles("SenseBridge.App", "*.xaml"))
            used.UnionWith(XamlKey().Matches(File.ReadAllText(file)).Select(m => m.Groups[1].Value));

        var prefixes = Load("SenseBridge.App/Localization/Strings.resx").Keys.Select(k => k[..k.IndexOf('.')]).ToHashSet();
        foreach (var file in SourceFiles("SenseBridge.App", "*.cs"))
        {
            foreach (Match m in KeyLiteral().Matches(File.ReadAllText(file)))
            {
                var key = m.Groups[1].Value;
                if (prefixes.Contains(key[..key.IndexOf('.')])) used.Add(key);
            }
        }

        foreach (var scene in LightingScenes.All)
        {
            used.Add($"Scene.{scene.Id}");
            used.Add($"Scene.{scene.Id}.Tagline");
        }
        foreach (var effect in Enum.GetNames<LightEffect>())
        {
            used.Add($"Effect.{effect}");
            used.Add($"Effect.{effect}.Hint");
        }
        used.UnionWith(Enum.GetNames<PlayerLedMode>().Select(m => $"Led.{m}"));
        used.UnionWith(Enum.GetNames<MuteLed>().Select(m => $"Mute.{m}"));

        var shell = Read("SenseBridge.App/ViewModels/ShellViewModel.cs");
        foreach (Match m in NavItem().Matches(shell))
        {
            used.Add($"Nav.{m.Groups[1].Value}");
            if (m.Groups[2].Success) used.Add($"Nav.{m.Groups[1].Value}.Blurb");
        }
        used.UnionWith(Swatch().Matches(Read("SenseBridge.App/ViewModels/LightingViewModel.cs")).Select(m => $"Swatch.{m.Groups[1].Value}"));
        var modes = Read("SenseBridge.Core/Triggers/TriggerModes.cs");
        used.UnionWith(TriggerMode().Matches(modes).Select(m => $"Trigger.Mode.{m.Groups[1].Value}"));
        used.UnionWith(TriggerParam().Matches(modes).Select(m => $"Trigger.Param.{m.Groups[1].Value}"));

        // Emulation: modes and virtual device names by EmulationMode, driver cards by the keys the page passes.
        foreach (var mode in Enum.GetValues<SenseBridge.Virtual.EmulationMode>())
        {
            used.Add($"Emulation.Mode.{mode}");
            if (mode != SenseBridge.Virtual.EmulationMode.Off) used.Add($"Emulation.Device.{mode}");
        }
        foreach (Match m in DriverCard().Matches(Read("SenseBridge.App/ViewModels/VirtualDevicesViewModel.cs")))
            used.UnionWith([$"Emulation.Driver.{m.Groups[1].Value}", $"Emulation.DriverNote.{m.Groups[1].Value}"]);

        // Mapping: control names and groups from the page's list, options from the profile enums.
        foreach (Match m in MappingControl().Matches(Read("SenseBridge.App/ViewModels/MappingViewModel.cs")))
        {
            used.Add($"Control.{m.Groups[1].Value}");
            used.Add($"Mapping.Group.{m.Groups[2].Value}");
        }
        used.UnionWith(Enum.GetNames<SenseBridge.Profiles.MouseAction>().Select(n => $"Mapping.Mouse.{n}"));
        used.UnionWith(Enum.GetNames<SenseBridge.Profiles.StickOutput>().Select(n => $"Mapping.Stick.{n}"));
        used.UnionWith(Enum.GetNames<SenseBridge.Profiles.DeadZoneShape>().Select(n => $"Mapping.Shape.{n}"));
        used.UnionWith(Enum.GetNames<SenseBridge.Profiles.GyroOutput>().Select(n => $"Mapping.Gyro.{n}"));
        used.UnionWith(Enum.GetNames<SenseBridge.Profiles.GyroActivation>().Select(n => $"Mapping.GyroWhen.{n}"));
        used.UnionWith(Enum.GetNames<SenseBridge.Profiles.TouchpadMode>().Select(n => $"Mapping.Touch.{n}"));
        used.UnionWith(Enum.GetNames<SenseBridge.Profiles.TouchZoneLayout>().Select(n => $"Mapping.Zones.{n}"));

        // Haptics: sources by HapticsSource, buffers and statuses as the page names them.
        foreach (var source in Enum.GetNames<SenseBridge.Haptics.HapticsSource>())
        {
            used.Add($"Haptics.Source.{source}");
            used.Add($"Haptics.Source.{source}.Hint");
        }
        used.UnionWith(Enum.GetNames<SenseBridge.Settings.SoundOutput>().Select(n => $"Sound.Output.{n}"));
        used.UnionWith(TriggerPreset().Matches(Read("SenseBridge.App/ViewModels/TriggersViewModel.cs")).Select(m => $"Triggers.Preset.{m.Groups[1].Value}"));
        var haptics = Read("SenseBridge.App/ViewModels/HapticsViewModel.cs");
        used.UnionWith(HapticsBuffer().Matches(haptics).Select(m => $"Haptics.Buffer.{m.Groups[1].Value}"));
        used.UnionWith(HapticsStatus().Matches(haptics).Select(m => $"Haptics.Status.{m.Groups[1].Value}"));

        // Zone names come from TriggerEffects.TryGetZone in Core.
        var core = Read("SenseBridge.Core/Triggers/TriggerEffects.cs");
        var zone = core[core.IndexOf("TryGetZone", StringComparison.Ordinal)..core.IndexOf("public static void Off", StringComparison.Ordinal)];
        used.UnionWith(Quoted().Matches(zone).Select(m => $"Zone.{m.Groups[1].Value}"));
        return used;
    }

    private static Dictionary<string, string> Load(string file) =>
        XDocument.Load(Path.Combine(Src, file)).Root!.Elements("data")
            .ToDictionary(e => (string)e.Attribute("name")!, e => (string)e.Element("value")!);

    private static string Read(string file) => File.ReadAllText(Path.Combine(Src, file));

    private static IEnumerable<string> SourceFiles(string project, string pattern) =>
        Directory.EnumerateFiles(Path.Combine(Src, project), pattern, SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                        !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal));

    private static IEnumerable<string> Placeholders(string text) => Placeholder().Matches(text).Select(m => m.Value).Order();

    [GeneratedRegex(@"\{\d+[^}]*\}")]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"\{l:T\s+([\w.]+)\}")]
    private static partial Regex XamlKey();

    [GeneratedRegex(@"new\(""(\w+)"", \d+\)")]
    private static partial Regex HapticsBuffer();

    [GeneratedRegex(@"new\(""(\w+)"", ""\w+"", \[")]
    private static partial Regex TriggerPreset();

    [GeneratedRegex(@"=> ""([A-Z]\w+)"",")]
    private static partial Regex HapticsStatus();

    [GeneratedRegex(@"""([A-Z][A-Za-z]*\.[A-Za-z][\w.]*)""")]
    private static partial Regex KeyLiteral();

    [GeneratedRegex(@"HostText\.[TF]\(""([\w.]+)""")]
    private static partial Regex HostCall();

    [GeneratedRegex(@"new(?:\s+NavItem)?\(""(\w+)"", SymbolRegular\.\w+(, \d+)?\)")]
    private static partial Regex NavItem();

    [GeneratedRegex(@"new\(""(\w+)"", ""#[0-9A-F]{6}""\)")]
    private static partial Regex Swatch();

    [GeneratedRegex(@"new\(""(\w+)"",\s*\[")]
    private static partial Regex TriggerMode();

    [GeneratedRegex(@"new\(""(\w+)"", \d+, \d+, \d+\)")]
    private static partial Regex TriggerParam();

    [GeneratedRegex(@"""(\w+)""")]
    private static partial Regex Quoted();

    [GeneratedRegex(@"new\(""(\w+)"", ""[^""]+"", \w+Page")]
    private static partial Regex DriverCard();

    [GeneratedRegex(@"new\(""([\w.]+)"", ""(\w+)""\)")]
    private static partial Regex MappingControl();
}
