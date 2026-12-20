using System.Globalization;
using HarfBuzzSharp;
using SkiaSharp;

namespace SenseBridge.BrandGen;

/// <summary>
/// "SenseBridge" set in Sora and converted to outlines (SPEC §9.3): "Sense" SemiBold 600, "Bridge" Regular 400,
/// tracking −1 %, kerning from the font (HarfBuzz). The dot of the "i" is replaced by the brand node.
/// Nothing depends on installed fonts afterwards. Units: font size 100, baseline at y = 0.
/// </summary>
internal sealed class Wordmark
{
    private const float Em = 100;
    private const float Tracking = -0.01f * Em;
    private const string Dotless = "ı";

    private Wordmark(string pathData, SKRect bounds, SKPoint node, float nodeRadius, float capHeight)
    {
        PathData = pathData;
        Bounds = bounds;
        Node = node;
        NodeRadius = nodeRadius;
        CapHeight = capHeight;
    }

    /// <summary>All letters as one SVG path.</summary>
    public string PathData { get; }

    /// <summary>Tight bounds of letters and node.</summary>
    public SKRect Bounds { get; }

    public SKPoint Node { get; }
    public float NodeRadius { get; }
    public float CapHeight { get; }

    public static Wordmark Build(string fontsDir)
    {
        var semibold = Path.Combine(fontsDir, "Sora-SemiBold.ttf");
        var regular = Path.Combine(fontsDir, "Sora-Regular.ttf");

        using var letters = new SKPath();
        var x = AppendRun(letters, semibold, "Sense", 0, out _);

        using var typeface = SKTypeface.FromFile(regular);
        using var font = new SKFont(typeface, Em);
        var hasDotless = font.GetGlyphs(Dotless)[0] != 0;

        // "Bridge" is shaped as one run so its kerning stays intact; the i is swapped for a dotless i.
        using var bridge = new SKPath();
        AppendRun(bridge, regular, hasDotless ? "Br" + Dotless + "dge" : "Bridge", x, out var glyphs);
        var iGlyph = font.GetGlyphs("i")[0];
        using var iPath = font.GetGlyphPath(iGlyph);
        var dot = TopContourBounds(iPath);
        var stem = glyphs[2];

        if (hasDotless)
        {
            letters.AddPath(bridge);
        }
        else
        {
            // No dotless i in the font: draw "Bridge" and drop the dot contour of the i.
            foreach (var (id, gx, gy) in glyphs)
            {
                using var g = font.GetGlyphPath(id);
                using var shape = id == iGlyph ? WithoutTopContour(g) : new SKPath(g);
                shape.Transform(SKMatrix.CreateTranslation(gx, gy));
                letters.AddPath(shape);
            }
        }

        using var stemPath = font.GetGlyphPath(stem.Id);
        var stemBounds = stemPath.TightBounds;
        var nodeRadius = Math.Max(dot.Width, dot.Height) / 2 * 1.15f;
        var node = new SKPoint(stem.X + stemBounds.MidX, dot.MidY);
        var bounds = letters.TightBounds;
        bounds.Union(new SKRect(node.X - nodeRadius, node.Y - nodeRadius, node.X + nodeRadius, node.Y + nodeRadius));
        return new Wordmark(letters.ToSvgPathData(), bounds, node, nodeRadius, Math.Abs(font.Metrics.CapHeight));
    }

    /// <summary>Any text in one font as outlines: (path at baseline 0, advance width).</summary>
    public static (string Path, double Width) TextOutline(string fontFile, string text, float size)
    {
        using var path = new SKPath();
        var width = AppendRun(path, fontFile, text, 0, out _, size, tracking: 0);
        return (path.ToSvgPathData(), width);
    }

    /// <summary>Shapes <paramref name="text"/> with HarfBuzz and appends glyph outlines at the pen position.</summary>
    private static float AppendRun(SKPath target, string fontFile, string text, float penX,
        out List<(ushort Id, float X, float Y)> placed, float size = Em, float? tracking = null)
    {
        using var blob = Blob.FromFile(fontFile);
        using var face = new Face(blob, 0);
        using var hbFont = new HarfBuzzSharp.Font(face);
        using var buffer = new HarfBuzzSharp.Buffer();
        buffer.AddUtf16(text);
        buffer.GuessSegmentProperties();
        hbFont.Shape(buffer);

        using var typeface = SKTypeface.FromFile(fontFile);
        using var font = new SKFont(typeface, size);
        var scale = size / face.UnitsPerEm;
        var track = tracking ?? Tracking * size / Em;
        placed = [];
        var infos = buffer.GlyphInfos;
        var positions = buffer.GlyphPositions;
        for (var i = 0; i < infos.Length; i++)
        {
            var id = (ushort)infos[i].Codepoint;
            var gx = penX + positions[i].XOffset * scale;
            var gy = -positions[i].YOffset * scale;
            using var glyph = font.GetGlyphPath(id);
            glyph.Transform(SKMatrix.CreateTranslation(gx, gy));
            target.AddPath(glyph);
            placed.Add((id, gx, gy));
            penX += positions[i].XAdvance * scale + track;
        }
        return penX;
    }

    private static List<SKPath> Contours(SKPath path)
    {
        var result = new List<SKPath>();
        using var iter = path.CreateRawIterator();
        var pts = new SKPoint[4];
        SKPath? current = null;
        SKPathVerb verb;
        while ((verb = iter.Next(pts)) != SKPathVerb.Done)
        {
            switch (verb)
            {
                case SKPathVerb.Move:
                    current = new SKPath();
                    result.Add(current);
                    current.MoveTo(pts[0]);
                    break;
                case SKPathVerb.Line:
                    current!.LineTo(pts[1]);
                    break;
                case SKPathVerb.Quad:
                    current!.QuadTo(pts[1], pts[2]);
                    break;
                case SKPathVerb.Conic:
                    current!.ConicTo(pts[1], pts[2], iter.ConicWeight());
                    break;
                case SKPathVerb.Cubic:
                    current!.CubicTo(pts[1], pts[2], pts[3]);
                    break;
                case SKPathVerb.Close:
                    current!.Close();
                    break;
            }
        }
        return result;
    }

    private static SKRect TopContourBounds(SKPath glyph)
    {
        var contours = Contours(glyph);
        var b = contours.OrderBy(c => c.TightBounds.Top).First().TightBounds;
        foreach (var c in contours) c.Dispose();
        return b;
    }

    private static SKPath WithoutTopContour(SKPath glyph)
    {
        var contours = Contours(glyph);
        var top = contours.OrderBy(c => c.TightBounds.Top).First();
        var result = new SKPath();
        foreach (var c in contours)
        {
            if (!ReferenceEquals(c, top)) result.AddPath(c);
            c.Dispose();
        }
        return result;
    }

    /// <summary>SVG for the letters (fill) plus the glowing node, with the baseline at <paramref name="baselineY"/>.</summary>
    public string Svg(double x, double baselineY, double fontSize, string textColor, string nodeColor, string glowId, bool glow = true)
    {
        var k = fontSize / Em;
        var nx = x + Node.X * k;
        var ny = baselineY + Node.Y * k;
        var nr = NodeRadius * k;
        var halo = glow ? MarkSpec.F($"<circle cx=\"{nx:0.##}\" cy=\"{ny:0.##}\" r=\"{nr * 2.6:0.##}\" fill=\"url(#{glowId})\"/>") : "";
        return MarkSpec.F($"<g transform=\"translate({x:0.###} {baselineY:0.###}) scale({k:0.#####})\"><path d=\"{PathData}\" fill=\"{textColor}\"/></g>") +
               halo +
               MarkSpec.F($"<circle cx=\"{nx:0.##}\" cy=\"{ny:0.##}\" r=\"{nr:0.##}\" fill=\"{nodeColor}\"/>");
    }

    public static string GlowDef(string id, string color) =>
        $"<radialGradient id=\"{id}\"><stop offset=\"0\" stop-color=\"{color}\" stop-opacity=\"0.55\"/><stop offset=\"0.45\" stop-color=\"{color}\" stop-opacity=\"0.18\"/><stop offset=\"1\" stop-color=\"{color}\" stop-opacity=\"0\"/></radialGradient>";

    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"Wordmark {Bounds.Width:0.#}×{Bounds.Height:0.#} (font 100), cap {CapHeight:0.#}, node r {NodeRadius:0.##}");
}
