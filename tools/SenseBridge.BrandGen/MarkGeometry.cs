using System.Globalization;
using System.Text;

namespace SenseBridge.BrandGen;

/// <summary>Brand colors (SPEC §8.3, §9.1). The pad neutral matches the text/tertiary token.</summary>
internal static class Brand
{
    public const string GradientStart = "#4F8BFF";
    public const string GradientEnd = "#A66BFF";
    public const string Accent = "#5B8CFF";
    public const string Danger = "#FF5C6C";
    public const string PadOnDark = "#8A92A4";
    public const string PadOnLight = "#5B6272";
    public const string TextOnDark = "#F2F4F8";
    public const string TextOnLight = "#151820";
    public const string TileTop = "#161A24";
    public const string TileBottom = "#0E1118";
    public const string BgBase = "#0B0D12";
}

/// <summary>
/// Concept C "Touch Bridge" on its own pixel grid. <see cref="Size"/> is the grid (64 for the master design,
/// 16–32 for hand-tuned small sizes whose strokes sit on whole pixels). The light bar runs from
/// (<see cref="BarX0"/>, <see cref="BarY"/>) to (<see cref="BarX1"/>, <see cref="BarY"/>); in its middle it breaks
/// into a haptic pulse; below it sits the rounded "touch surface".
/// </summary>
internal sealed record MarkSpec(
    double Size,
    double BarY, double BarX0, double BarX1, double BarStroke,
    double PadX, double PadY, double PadW, double PadH, double PadR, double PadStroke,
    double PulseFrom = 0.34, double PulseTo = 0.66, double PulseAmp = 0, double PulsePeriods = 0, double PulseSign = 1)
{
    /// <summary>Master design (SPEC §9.1 grid 64): full pulse, 1.5 periods, envelope 0 → max → 0.</summary>
    public static MarkSpec Master { get; } = new(64, 20, 10, 54, 6, 15, 32, 34, 20, 7, 4, PulseAmp: 6.5, PulsePeriods: 1.5);

    /// <summary>32 px: the pulse becomes one hump (SPEC §9.1).</summary>
    public static MarkSpec Px32 { get; } = new(32, 10, 6, 26, 4, 8, 17, 16, 9, 3.5, 2, PulseAmp: 3, PulsePeriods: 0.5, PulseSign: -1);

    /// <summary>24 / 20 / 16 px: no pulse, strokes on whole pixels.</summary>
    public static MarkSpec Px24 { get; } = new(24, 7.5, 5, 19, 3, 6, 13, 12, 7, 2.5, 2);
    public static MarkSpec Px20 { get; } = new(20, 6, 4, 16, 2, 4.5, 10.5, 11, 6, 2, 1);
    public static MarkSpec Px16 { get; } = new(16, 5, 3, 13, 2, 3.5, 8.5, 9, 5, 1.5, 1);

    /// <summary>Tray "Bluetooth" state: the same small marks with a small hump (SPEC §9.4).</summary>
    public MarkSpec WithHump(double amp) => this with { PulseAmp = amp, PulsePeriods = 0.5, PulseSign = -1, PulseFrom = 0.3, PulseTo = 0.7 };

    public string BarPath()
    {
        if (PulseAmp <= 0) return F($"M {BarX0} {BarY} H {BarX1}");
        var px0 = BarX0 + PulseFrom * (BarX1 - BarX0);
        var px1 = BarX0 + PulseTo * (BarX1 - BarX0);
        var sb = new StringBuilder(F($"M {BarX0} {BarY} H {px0}"));
        const int samples = 96;
        for (var i = 1; i <= samples; i++)
        {
            var u = i / (double)samples;
            var x = px0 + u * (px1 - px0);
            var y = BarY + PulseSign * PulseAmp * Math.Sin(Math.PI * u) * Math.Sin(2 * Math.PI * PulsePeriods * u);
            sb.Append(F($" L {x} {y}"));
        }
        sb.Append(F($" H {BarX1}"));
        return sb.ToString();
    }

    /// <summary>The mark's drawing (no &lt;svg&gt; wrapper). <paramref name="bar"/> / <paramref name="pad"/> are fills or url(#id).</summary>
    public string Body(string bar, string pad) =>
        F($"<rect x=\"{PadX}\" y=\"{PadY}\" width=\"{PadW}\" height=\"{PadH}\" rx=\"{PadR}\" fill=\"none\" stroke=\"{pad}\" stroke-width=\"{PadStroke}\"/>") +
        F($"<path d=\"{BarPath()}\" fill=\"none\" stroke=\"{bar}\" stroke-width=\"{BarStroke}\" stroke-linecap=\"round\" stroke-linejoin=\"round\"/>");

    public string GradientDef(string id) =>
        F($"<linearGradient id=\"{id}\" gradientUnits=\"userSpaceOnUse\" x1=\"{BarX0}\" y1=\"0\" x2=\"{BarX1}\" y2=\"0\">") +
        $"<stop offset=\"0\" stop-color=\"{Brand.GradientStart}\"/><stop offset=\"1\" stop-color=\"{Brand.GradientEnd}\"/></linearGradient>";

    public static string F(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
}

/// <summary>Builds standalone SVG documents for marks, icons and tray states.</summary>
internal static class MarkSvg
{
    private static int _id;

    private static string NextId(string prefix) => $"{prefix}{++_id}";

    public static string Doc(double size, string defs, string body, double? width = null, double? height = null) =>
        MarkSpec.F($"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{width ?? size}\" height=\"{height ?? size}\" viewBox=\"0 0 {width ?? size} {height ?? size}\">") +
        (defs.Length > 0 ? $"<defs>{defs}</defs>" : "") + body + "</svg>";

    /// <summary>Colour mark on a transparent background. <paramref name="onLight"/> picks the darker pad neutral.</summary>
    public static string Mark(MarkSpec spec, bool onLight)
    {
        var g = NextId("bar");
        return Doc(spec.Size, spec.GradientDef(g), spec.Body($"url(#{g})", onLight ? Brand.PadOnLight : Brand.PadOnDark));
    }

    /// <summary>Single-colour mark (tray, embossing, one-colour print).</summary>
    public static string Mono(MarkSpec spec, string color) => Doc(spec.Size, "", spec.Body(color, color));

    /// <summary>
    /// App icon: squircle tile with a vertical gradient and a 1-unit top rim light, mark at 80 %
    /// (SPEC §9.1). Glow behind the light bar from 48 px.
    /// </summary>
    public static string AppIcon(MarkSpec spec, bool glow, double? scale = null)
    {
        var s = spec.Size;
        var g = NextId("bar");
        var tile = NextId("tile");
        var rim = NextId("rim");
        var clip = NextId("clip");
        var blur = NextId("glow");
        var shape = Squircle(s);
        var k = scale ?? 0.8;
        var offset = s * (1 - k) / 2;
        var defs =
            spec.GradientDef(g) +
            MarkSpec.F($"<linearGradient id=\"{tile}\" x1=\"0\" y1=\"0\" x2=\"0\" y2=\"1\"><stop offset=\"0\" stop-color=\"{Brand.TileTop}\"/><stop offset=\"1\" stop-color=\"{Brand.TileBottom}\"/></linearGradient>") +
            MarkSpec.F($"<linearGradient id=\"{rim}\" x1=\"0\" y1=\"0\" x2=\"0\" y2=\"1\"><stop offset=\"0\" stop-color=\"#FFFFFF\" stop-opacity=\"0.10\"/><stop offset=\"0.35\" stop-color=\"#FFFFFF\" stop-opacity=\"0\"/></linearGradient>") +
            $"<clipPath id=\"{clip}\"><path d=\"{shape}\"/></clipPath>" +
            MarkSpec.F($"<filter id=\"{blur}\" x=\"-30%\" y=\"-60%\" width=\"160%\" height=\"220%\"><feGaussianBlur stdDeviation=\"{spec.Size * 3 / 64}\"/></filter>");
        var bar = MarkSpec.F($"<path d=\"{spec.BarPath()}\" fill=\"none\" stroke=\"url(#{g})\" stroke-width=\"{spec.BarStroke}\" stroke-linecap=\"round\" stroke-linejoin=\"round\"/>");
        var body =
            $"<path d=\"{shape}\" fill=\"url(#{tile})\"/>" +
            MarkSpec.F($"<path d=\"{shape}\" fill=\"none\" stroke=\"url(#{rim})\" stroke-width=\"{Math.Max(1, s / 32)}\" clip-path=\"url(#{clip})\"/>") +
            MarkSpec.F($"<g transform=\"translate({offset} {offset}) scale({k})\">") +
            (glow ? $"<g filter=\"url(#{blur})\" opacity=\"0.35\">{bar}</g>" : "") +
            spec.Body($"url(#{g})", Brand.PadOnDark) +
            "</g>";
        return Doc(s, defs, body);
    }

    /// <summary>Hand-tuned app icon tiles for 16–32 px: the small marks drawn 1:1 inside a tile of the same grid.</summary>
    public static string SmallAppIcon(int px)
    {
        // Mark coordinates chosen so every stroke edge lands on a whole pixel inside the tile.
        var spec = px switch
        {
            16 => new MarkSpec(16, 5, 4, 12, 2, 4.5, 8.5, 7, 4, 1, 1),
            20 => new MarkSpec(20, 6, 5, 15, 2, 5.5, 9.5, 9, 5, 1.5, 1),
            24 => new MarkSpec(24, 7, 6, 18, 2, 6.5, 11.5, 11, 6, 2, 1),
            _ => new MarkSpec(32, 10.5, 8, 24, 3, 9, 16, 14, 8, 3, 2, PulseAmp: 2.5, PulsePeriods: 0.5, PulseSign: -1),
        };
        var g = NextId("bar");
        var tile = NextId("tile");
        var defs = spec.GradientDef(g) +
            $"<linearGradient id=\"{tile}\" x1=\"0\" y1=\"0\" x2=\"0\" y2=\"1\"><stop offset=\"0\" stop-color=\"{Brand.TileTop}\"/><stop offset=\"1\" stop-color=\"{Brand.TileBottom}\"/></linearGradient>";
        return Doc(px, defs, $"<path d=\"{Squircle(px)}\" fill=\"url(#{tile})\"/>" + spec.Body($"url(#{g})", Brand.PadOnDark));
    }

    /// <summary>
    /// Tray icon for one state (SPEC §9.4), drawn on the small-mark grid. A badge cuts a 1 px gap into the mark
    /// so it stays readable on any taskbar colour.
    /// </summary>
    public static string Tray(MarkSpec spec, string markColor, string? badgeColor, double markOpacity = 1)
    {
        var s = spec.Size;
        // Badge: 4 px on the 16 grid, tucked into the corner so it covers as little of the touch surface as possible.
        var r = s / 16 * 2;
        var cx = s - r - s / 16 * 0.25;
        var cy = s - r - s / 16 * 0.25;
        var mask = NextId("cut");
        var defs = badgeColor is null ? "" :
            MarkSpec.F($"<mask id=\"{mask}\" maskUnits=\"userSpaceOnUse\" x=\"0\" y=\"0\" width=\"{s}\" height=\"{s}\"><rect width=\"{s}\" height=\"{s}\" fill=\"#FFFFFF\"/><circle cx=\"{cx}\" cy=\"{cy}\" r=\"{r + s / 16}\" fill=\"#000000\"/></mask>");
        var body = MarkSpec.F($"<g opacity=\"{markOpacity}\"") + (badgeColor is null ? "" : $" mask=\"url(#{mask})\"") + ">" +
                   spec.Body(markColor, markColor) + "</g>" +
                   (badgeColor is null ? "" : MarkSpec.F($"<circle cx=\"{cx}\" cy=\"{cy}\" r=\"{r}\" fill=\"{badgeColor}\"/>"));
        return Doc(s, defs, body);
    }

    /// <summary>Superellipse (n = 5) tile: softer than a rounded rectangle, reads as a "squircle" (SPEC §9.1).</summary>
    public static string Squircle(double size, double n = 5)
    {
        var a = size / 2;
        var sb = new StringBuilder();
        const int steps = 128;
        for (var i = 0; i <= steps; i++)
        {
            var t = 2 * Math.PI * i / steps;
            var c = Math.Cos(t);
            var s = Math.Sin(t);
            var x = a + a * Math.Sign(c) * Math.Pow(Math.Abs(c), 2 / n);
            var y = a + a * Math.Sign(s) * Math.Pow(Math.Abs(s), 2 / n);
            sb.Append(i == 0 ? "M " : " L ").Append(MarkSpec.F($"{x:0.###} {y:0.###}"));
        }
        return sb.Append(" Z").ToString();
    }
}
