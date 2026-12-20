using System.Globalization;

namespace SenseBridge.Theming;

/// <summary>An sRGB colour with optional alpha.</summary>
public readonly record struct Rgb(byte R, byte G, byte B, byte A = 255)
{
    /// <summary>Parses #RRGGBB or #AARRGGBB (XAML order).</summary>
    public static Rgb Parse(string hex)
    {
        ArgumentNullException.ThrowIfNull(hex);
        var h = hex.TrimStart('#');
        var v = uint.Parse(h, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return h.Length switch
        {
            6 => new Rgb((byte)(v >> 16), (byte)(v >> 8), (byte)v),
            8 => new Rgb((byte)(v >> 16), (byte)(v >> 8), (byte)v, (byte)(v >> 24)),
            _ => throw new FormatException($"Not a colour: {hex}"),
        };
    }

    public override string ToString() =>
        A == 255 ? $"#{R:X2}{G:X2}{B:X2}" : $"#{A:X2}{R:X2}{G:X2}{B:X2}";
}

/// <summary>Lightness (0–1), chroma and hue (degrees) in OKLCH (Björn Ottosson's OKLab, 2020).</summary>
public readonly record struct Oklch(double L, double C, double H);

/// <summary>
/// Colour maths for the design system (SPEC §8.3, §8.4): WCAG 2.x contrast and OKLCH conversions.
/// Pure functions, no UI dependencies, so tests and the brand tool use exactly what the app uses.
/// </summary>
public static class ColorMath
{
    /// <summary>Default brand accent "Bridge Blue" (SPEC §8.3).</summary>
    public static Rgb BrandAccent { get; } = new(0x5B, 0x8C, 0xFF);

    /// <summary>
    /// Minimum relative luminance for a dynamic accent. 0.20 keeps ≥ 3:1 against every dark surface (UI components,
    /// WCAG 1.4.11) and ≥ 4.5:1 for dark text on the accent (WCAG 1.4.3). Derived in docs/BRAND.md.
    /// </summary>
    public const double MinAccentLuminance = 0.20;

    public static double Linear(byte channel)
    {
        var c = channel / 255.0;
        return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
    }

    /// <summary>Linear light (0-1) to an sRGB byte.</summary>
    public static byte Encode(double linear)
    {
        var c = linear <= 0.0031308 ? 12.92 * linear : 1.055 * Math.Pow(linear, 1 / 2.4) - 0.055;
        return (byte)Math.Clamp(Math.Round(c * 255), 0, 255);
    }

    /// <summary>WCAG relative luminance (0 = black, 1 = white).</summary>
    public static double Luminance(Rgb c) => 0.2126 * Linear(c.R) + 0.7152 * Linear(c.G) + 0.0722 * Linear(c.B);

    /// <summary>WCAG contrast ratio, 1–21.</summary>
    public static double Contrast(Rgb a, Rgb b)
    {
        var la = Luminance(a);
        var lb = Luminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    /// <summary>Composites a translucent colour over an opaque background.</summary>
    public static Rgb Over(Rgb top, Rgb background)
    {
        var a = top.A / 255.0;
        byte Mix(byte f, byte b) => (byte)Math.Round(f * a + b * (1 - a));
        return new Rgb(Mix(top.R, background.R), Mix(top.G, background.G), Mix(top.B, background.B));
    }

    public static Oklch ToOklch(Rgb c)
    {
        double r = Linear(c.R), g = Linear(c.G), b = Linear(c.B);
        var l = Math.Cbrt(0.4122214708 * r + 0.5363325363 * g + 0.0514459929 * b);
        var m = Math.Cbrt(0.2119034982 * r + 0.6806995451 * g + 0.1073969566 * b);
        var s = Math.Cbrt(0.0883024619 * r + 0.2817188376 * g + 0.6299787005 * b);
        var L = 0.2104542553 * l + 0.7936177850 * m - 0.0040720468 * s;
        var A = 1.9779984951 * l - 2.4285922050 * m + 0.4505937099 * s;
        var B = 0.0259040371 * l + 0.7827717662 * m - 0.8086757660 * s;
        var h = Math.Atan2(B, A) * 180 / Math.PI;
        return new Oklch(L, Math.Sqrt(A * A + B * B), h < 0 ? h + 360 : h);
    }

    /// <summary>OKLCH → sRGB. Out-of-gamut colours lose chroma (hue and lightness kept) until they fit.</summary>
    public static Rgb FromOklch(Oklch c)
    {
        var chroma = c.C;
        for (var i = 0; i < 40; i++)
        {
            if (TryFromOklch(c with { C = chroma }, out var rgb)) return rgb;
            chroma *= 0.92;
        }
        TryFromOklch(c with { C = 0 }, out var grey);
        return grey;
    }

    private static bool TryFromOklch(Oklch c, out Rgb rgb)
    {
        var hr = c.H * Math.PI / 180;
        var a = c.C * Math.Cos(hr);
        var b = c.C * Math.Sin(hr);
        var l = Math.Pow(c.L + 0.3963377774 * a + 0.2158037573 * b, 3);
        var m = Math.Pow(c.L - 0.1055613458 * a - 0.0638541728 * b, 3);
        var s = Math.Pow(c.L - 0.0894841775 * a - 1.2914855480 * b, 3);
        var r = 4.0767416621 * l - 3.3077115913 * m + 0.2309699292 * s;
        var g = -1.2684380046 * l + 2.6097574011 * m - 0.3413193965 * s;
        var bl = -0.0041960863 * l - 0.7034186147 * m + 1.7076147010 * s;
        const double eps = 1e-4;
        var inGamut = r >= -eps && r <= 1 + eps && g >= -eps && g <= 1 + eps && bl >= -eps && bl <= 1 + eps;
        rgb = new Rgb(Encode(Math.Clamp(r, 0, 1)), Encode(Math.Clamp(g, 0, 1)), Encode(Math.Clamp(bl, 0, 1)));
        return inGamut;
    }

    /// <summary>
    /// Dynamic accent from the lightbar colour (SPEC §8.4): the same hue, lightened in OKLCH just enough to reach
    /// <see cref="MinAccentLuminance"/>. A lightbar that is off (near black) gives the brand accent.
    /// </summary>
    public static Rgb AccentFromLightbar(Rgb lightbar)
    {
        if (Math.Max(lightbar.R, Math.Max(lightbar.G, lightbar.B)) < 16) return BrandAccent;
        if (Luminance(lightbar) >= MinAccentLuminance) return lightbar with { A = 255 };

        var start = ToOklch(lightbar);
        double lo = start.L, hi = 1.0;
        var best = FromOklch(start with { L = hi });
        for (var i = 0; i < 30; i++)
        {
            var mid = (lo + hi) / 2;
            var candidate = FromOklch(start with { L = mid });
            if (Luminance(candidate) >= MinAccentLuminance)
            {
                best = candidate;
                hi = mid;
            }
            else
            {
                lo = mid;
            }
        }
        return best;
    }

    /// <summary>Black-ish or white text, whichever contrasts more with <paramref name="background"/>.</summary>
    public static Rgb TextOn(Rgb background, Rgb dark, Rgb light) =>
        Contrast(dark, background) >= Contrast(light, background) ? dark : light;
}
