using System.Reflection;
using System.Xml.Linq;
using SenseBridge.Theming;

namespace SenseBridge.Tests;

/// <summary>
/// SPEC §8.3: every text/background pair in the design tokens meets WCAG AA (≥ 4.5:1 for text);
/// SPEC §8.4: the dynamic accent stays readable for any lightbar colour.
/// </summary>
public class DesignTokenTests
{
    private const double TextAA = 4.5;
    private const double UiAA = 3.0;

    private static readonly string[] Surfaces = ["Color.Bg.Base", "Color.Surface.1", "Color.Surface.2", "Color.Surface.3"];
    private static readonly string[] TextColors = ["Color.Text.Primary", "Color.Text.Secondary", "Color.Text.Tertiary", "Color.Accent.Default"];
    private static readonly string[] StatusColors = ["Color.Status.Success", "Color.Status.Warning", "Color.Status.Danger"];

    public static TheoryData<string> Themes => new() { "Tokens.xaml", "Tokens.Light.xaml" };

    [Theory]
    [MemberData(nameof(Themes))]
    public void TextOnEverySurfaceMeetsAA(string file)
    {
        var t = Load(file);
        var failures = new List<string>();
        foreach (var text in TextColors)
        {
            foreach (var surface in Surfaces) Check(t, text, surface, TextAA, failures);
        }
        foreach (var status in StatusColors) Check(t, status, "Color.Surface.1", TextAA, failures);
        Check(t, "Color.Text.OnAccent", "Color.Accent.Default", TextAA, failures);
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    [Theory]
    [MemberData(nameof(Themes))]
    public void BothThemesDefineTheSameColourKeys(string file)
    {
        var dark = Load("Tokens.xaml").Keys.ToHashSet();
        var other = Load(file).Keys.ToHashSet();
        Assert.Empty(dark.Except(other));
    }

    [Theory]
    [InlineData(0x00, 0x00, 0x40)] // the dark blue default lightbar seen in the Lab screenshot
    [InlineData(0x00, 0x40, 0xFF)]
    [InlineData(0xFF, 0x00, 0x10)]
    [InlineData(0x80, 0x00, 0xFF)]
    [InlineData(0x00, 0xFF, 0x50)]
    [InlineData(0xFF, 0xC0, 0x00)]
    [InlineData(0x20, 0x20, 0x20)]
    [InlineData(0xFF, 0xFF, 0xFF)]
    [InlineData(0x10, 0x00, 0x00)]
    public void DynamicAccentIsReadableOnDarkSurfaces(byte r, byte g, byte b)
    {
        var t = Load("Tokens.xaml");
        var accent = ColorMath.AccentFromLightbar(new Rgb(r, g, b));
        Assert.True(ColorMath.Luminance(accent) >= ColorMath.MinAccentLuminance - 0.005, $"{accent} too dark");
        foreach (var surface in Surfaces)
        {
            var c = ColorMath.Contrast(accent, t[surface]);
            Assert.True(c >= UiAA, $"{accent} on {surface}: {c:0.00}");
        }
        Assert.True(ColorMath.Contrast(t["Color.Text.OnAccent"], accent) >= TextAA, $"text on {accent}");
    }

    [Fact]
    public void DynamicAccentKeepsTheHue()
    {
        var lightbar = new Rgb(0x00, 0x00, 0x40);
        var accent = ColorMath.AccentFromLightbar(lightbar);
        var hueDelta = Math.Abs(ColorMath.ToOklch(lightbar).H - ColorMath.ToOklch(accent).H);
        Assert.True(Math.Min(hueDelta, 360 - hueDelta) < 6, $"hue moved {hueDelta:0.0}°");
        Assert.True(ColorMath.Luminance(accent) > ColorMath.Luminance(lightbar));
    }

    [Fact]
    public void LightbarOffGivesTheBrandAccent() =>
        Assert.Equal(ColorMath.BrandAccent, ColorMath.AccentFromLightbar(new Rgb(0, 0, 0)));

    [Theory]
    [InlineData("#FFFFFF", "#000000", 21.0)]
    [InlineData("#777777", "#FFFFFF", 4.48)]
    public void ContrastMatchesWcagExamples(string a, string b, double expected) =>
        Assert.Equal(expected, ColorMath.Contrast(Rgb.Parse(a), Rgb.Parse(b)), 2);

    [Fact]
    public void OklchRoundTrips()
    {
        foreach (var hex in new[] { "#5B8CFF", "#A66BFF", "#3DD68C", "#FF5C6C", "#14171F" })
        {
            var c = Rgb.Parse(hex);
            var back = ColorMath.FromOklch(ColorMath.ToOklch(c));
            Assert.InRange(Math.Abs(back.R - c.R) + Math.Abs(back.G - c.G) + Math.Abs(back.B - c.B), 0, 3);
        }
    }

    private static void Check(Dictionary<string, Rgb> t, string fg, string bg, double min, List<string> failures)
    {
        var background = t[bg];
        var foreground = ColorMath.Over(t[fg], background);
        var ratio = ColorMath.Contrast(foreground, background);
        if (ratio < min) failures.Add($"{fg} {t[fg]} on {bg} {background}: {ratio:0.00}:1 < {min}");
    }

    private static Dictionary<string, Rgb> Load(string file)
    {
        var path = Path.Combine(RepoRoot(), "src", "SenseBridge.App", "Theme", file);
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        return XDocument.Load(path).Root!.Elements()
            .Where(e => e.Name.LocalName == "Color")
            .ToDictionary(e => (string)e.Attribute(x + "Key")!, e => Rgb.Parse(e.Value.Trim()));
    }

    internal static string RepoRoot()
    {
        // Recorded at build time, so a build into another folder (not the repo's bin) still finds the sources.
        var recorded = typeof(DesignTokenTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "RepoRoot")?.Value;
        if (recorded is not null && File.Exists(Path.Combine(recorded, "SenseBridge.sln"))) return recorded;
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "SenseBridge.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("SenseBridge.sln not found above the test binaries");
    }
}
