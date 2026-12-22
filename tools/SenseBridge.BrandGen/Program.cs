using System.Globalization;
using System.Text;
using System.Xml.Linq;
using SenseBridge.BrandGen;
using SenseBridge.Theming;

// Builds every brand file in assets/brand from code (SPEC §9.5): SVG sources, PNG and ICO renders, and the
// brand board page. Run through tools/build-brand.ps1. Output is deterministic.
var root = args.Length > 0 ? Path.GetFullPath(args[0]) : FindRepoRoot();
var outDir = Path.Combine(root, "assets", "brand");
var fonts = Path.Combine(AppContext.BaseDirectory, "fonts");
Directory.CreateDirectory(outDir);
Directory.CreateDirectory(Path.Combine(outDir, "png"));
Directory.CreateDirectory(Path.Combine(outDir, "tray"));

var wm = Wordmark.Build(fonts);
Console.WriteLine(wm);
var written = new List<string>();

void Save(string relative, string content)
{
    var path = Path.Combine(outDir, relative);
    File.WriteAllText(path, content, new UTF8Encoding(false));
    written.Add(relative);
}

void SavePng(string relative, string svg, int w, int h)
{
    File.WriteAllBytes(Path.Combine(outDir, relative), Render.Png(svg, w, h));
    written.Add(relative);
}

// ── Mark ───────────────────────────────────────────────────────────────────
var master = MarkSpec.Master;
Save("mark.svg", MarkSvg.Mark(master, onLight: false));
Save("mark-on-light.svg", MarkSvg.Mark(master, onLight: true));
Save("mark-mono-white.svg", MarkSvg.Mono(master, "#FFFFFF"));
Save("mark-mono-black.svg", MarkSvg.Mono(master, "#000000"));
var small = new Dictionary<int, MarkSpec> { [16] = MarkSpec.Px16, [20] = MarkSpec.Px20, [24] = MarkSpec.Px24, [32] = MarkSpec.Px32 };
foreach (var (px, spec) in small) Save($"mark-{px}.svg", MarkSvg.Mark(spec, onLight: false));

// ── App icon (SPEC §9.1: tile, mark at 80 %, glow from 48 px; 16–32 hand-tuned) ────────────────────────
string AppIconSvg(int px) => px switch
{
    <= 32 => MarkSvg.SmallAppIcon(px),
    < 48 => MarkSvg.AppIcon(master, glow: false),
    _ => MarkSvg.AppIcon(master, glow: true),
};
Save("app-icon.svg", AppIconSvg(256));
foreach (var px in new[] { 16, 20, 24, 32 }) Save($"app-icon-{px}.svg", AppIconSvg(px));
int[] icoSizes = [16, 20, 24, 32, 40, 48, 64, 256];
Render.Ico(Path.Combine(outDir, "app.ico"), icoSizes.Select(s => (s, AppIconSvg(s))));
written.Add("app.ico");
SavePng("png/app-icon-256.png", AppIconSvg(256), 256, 256);
SavePng("png/avatar-512.png", AppIconSvg(256), 512, 512);
SavePng("png/mark-512.png", MarkSvg.Mark(master, false), 512, 512);

// ── Tray icons (SPEC §9.4) ─────────────────────────────────────────────────
var traySpecs = new Dictionary<int, MarkSpec>
{
    [16] = MarkSpec.Px16,
    [20] = MarkSpec.Px20,
    [24] = MarkSpec.Px24,
    [32] = MarkSpec.Px32 with { PulseAmp = 0 },
};
var humps = new Dictionary<int, double> { [16] = 2, [20] = 2.5, [24] = 3, [32] = 3.5 };
var trayStates = new List<(string Name, Func<int, MarkSpec> Spec, string? Badge, double Opacity)>
{
    ("none", px => traySpecs[px], null, 0.45),
    ("usb", px => traySpecs[px], null, 1),
    ("bt", px => traySpecs[px].WithHump(humps[px]), null, 1),
    ("usb-virtual", px => traySpecs[px], Brand.Accent, 1),
    ("bt-virtual", px => traySpecs[px].WithHump(humps[px]), Brand.Accent, 1),
    ("usb-low", px => traySpecs[px], Brand.Danger, 1),
    ("bt-low", px => traySpecs[px].WithHump(humps[px]), Brand.Danger, 1),
};
var taskbars = new[] { (Name: "dark", Color: "#FFFFFF"), (Name: "light", Color: "#1B1E26") };
foreach (var (name, spec, badge, opacity) in trayStates)
{
    foreach (var (theme, color) in taskbars)
    {
        Render.Ico(Path.Combine(outDir, "tray", $"tray-{name}-{theme}.ico"),
            traySpecs.Keys.Select(px => (px, MarkSvg.Tray(spec(px), color, badge, opacity))));
        written.Add($"tray/tray-{name}-{theme}.ico");
    }
}

// ── Wordmark and lockups (SPEC §9.3) ───────────────────────────────────────
var lockup = new Lockups(wm, master);
Save("logo.svg", lockup.Horizontal(onLight: false));
Save("logo-on-light.svg", lockup.Horizontal(onLight: true));
Save("logo-stacked.svg", lockup.Stacked(onLight: false));
Save("logo-stacked-on-light.svg", lockup.Stacked(onLight: true));
Save("logo-mono-white.svg", lockup.Horizontal(onLight: false, mono: "#FFFFFF"));
Save("logo-mono-black.svg", lockup.Horizontal(onLight: true, mono: "#000000"));
Save("readme-banner-dark.svg", lockup.Banner(onLight: false));
Save("readme-banner-light.svg", lockup.Banner(onLight: true));
var social = lockup.SocialPreview(fonts);
Save("social-preview.svg", social);
SavePng("social-preview.png", social, 1280, 640);
SavePng("png/logo-1200.png", lockup.Horizontal(onLight: false), 1200, (int)Math.Round(1200 / lockup.HorizontalAspect));

// ── Brand board (the page for reviewing the logo; also assets/brand/brand-preview.html) ──────────────────────
var tokens = LoadTokens(Path.Combine(root, "src", "SenseBridge.App", "Theme", "Tokens.xaml"));
var board = Board.Build(outDir, tokens, lockup, wm);
Save("brand-preview.html", board);

Console.WriteLine($"Wrote {written.Count} files to {outDir}");
return 0;

static Dictionary<string, Rgb> LoadTokens(string path)
{
    XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
    return XDocument.Load(path).Root!.Elements()
        .Where(e => e.Name.LocalName == "Color")
        .ToDictionary(e => (string)e.Attribute(x + "Key")!, e => Rgb.Parse(e.Value.Trim()));
}

static string FindRepoRoot()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "SenseBridge.sln"))) dir = dir.Parent;
    return dir?.FullName ?? throw new DirectoryNotFoundException("Run from inside the repository or pass its path.");
}

namespace SenseBridge.BrandGen
{
    /// <summary>Lockups (SPEC §9.3): horizontal, stacked, banners, social preview. Clear space = 2 node diameters.</summary>
    internal sealed class Lockups(Wordmark wm, MarkSpec mark)
    {
        // Visible extent of the master mark in its 64 grid (pulse top to pad bottom, bar caps included).
        private const double MarkLeft = 7, MarkTop = 10.5, MarkWidth = 50, MarkHeight = 43.5;
        private const double FontSize = 100;

        private double Cap => Math.Abs(wm.CapHeight) * FontSize / 100;
        private double Clear => 4 * wm.NodeRadius * FontSize / 100;

        public double HorizontalAspect { get; private set; } = 4;

        public string Horizontal(bool onLight, string? mono = null)
        {
            var (body, defs, w, h) = HorizontalParts(onLight, mono, 0, 0);
            HorizontalAspect = w / h;
            return MarkSvg.Doc(0, defs, body, w, h);
        }

        public (string Body, string Defs, double Width, double Height) HorizontalParts(bool onLight, string? mono, double ox, double oy)
        {
            var m = 1.5 * Cap / MarkHeight;
            var top = Math.Min(-Cap / 2 - MarkHeight * m / 2, wm.Bounds.Top);
            var bottom = Math.Max(-Cap / 2 + MarkHeight * m / 2, wm.Bounds.Bottom);
            var baseline = oy + Clear - top;
            var markX = ox + Clear - MarkLeft * m;
            var markY = baseline - Cap / 2 - (MarkTop + MarkHeight / 2) * m;
            var textX = ox + Clear + MarkWidth * m + 0.55 * Cap - wm.Bounds.Left;
            var width = textX + wm.Bounds.Right + Clear - ox;
            var height = bottom - top + 2 * Clear;
            var (defs, markBody) = MarkGroup(markX, markY, m, onLight, mono);
            var glow = "glow" + (onLight ? "L" : "D");
            defs += mono is null ? Wordmark.GlowDef(glow, Brand.Accent) : "";
            var text = wm.Svg(textX, baseline, FontSize, mono ?? (onLight ? Brand.TextOnLight : Brand.TextOnDark),
                mono ?? Brand.Accent, glow, glow: mono is null);
            return (markBody + text, defs, width, height);
        }

        public string Stacked(bool onLight)
        {
            var m = 2.6 * Cap / MarkHeight;
            var textWidth = wm.Bounds.Width;
            var width = Math.Max(MarkWidth * m, textWidth) + 2 * Clear;
            var markX = (width - MarkWidth * m) / 2 - MarkLeft * m;
            var markY = Clear - MarkTop * m;
            var baseline = Clear + MarkHeight * m + 0.5 * Cap - wm.Bounds.Top;
            var height = baseline + wm.Bounds.Bottom + Clear;
            var textX = (width - textWidth) / 2 - wm.Bounds.Left;
            var (defs, markBody) = MarkGroup(markX, markY, m, onLight, null);
            defs += Wordmark.GlowDef("glowS", Brand.Accent);
            return MarkSvg.Doc(0, defs, markBody + wm.Svg(textX, baseline, FontSize, onLight ? Brand.TextOnLight : Brand.TextOnDark, Brand.Accent, "glowS"), width, height);
        }

        /// <summary>
        /// README banner, transparent, for GitHub's dark or light theme (&lt;picture&gt;). The bar and the node slowly take
        /// the colours of lighting scenes, the way the app's accent follows the lightbar (SPEC §8.4); still for viewers who
        /// ask for reduced motion.
        /// </summary>
        public string Banner(bool onLight)
        {
            const double w = 1280, h = 320;
            var (body, defs, lw, lh) = HorizontalParts(onLight, null, 0, 0);
            var k = Math.Min(760 / lw, 150 / lh);
            var x = (w - lw * k) / 2;
            var y = (h - lh * k) / 2;
            return MarkSvg.Doc(0, defs + SceneFlow(onLight), MarkSpec.F($"<g transform=\"translate({x:0.##} {y:0.##}) scale({k:0.####})\">{body}</g>"), w, h);
        }

        /// <summary>
        /// CSS that walks bar, node and glow once around the colour wheel, like the Rainbow scene. Neighbouring keyframes
        /// are about 45° apart and the bar's right end trails one step behind, so a blend never passes through grey.
        /// </summary>
        private static string SceneFlow(bool onLight)
        {
            // Starts on the static brand colours (blue → violet), so the first frame and reduced motion look the same.
            string[] scenes = onLight
                ? [Brand.GradientStart, "#0A9CC4", "#1A9E5C", "#C99A00", "#E5622B", "#D93A55", "#C23BB8", Brand.GradientEnd]
                : [Brand.GradientStart, "#35C8F0", "#4BD98A", "#F5C84C", "#FF8A4D", "#FF5C7A", "#E05CE0", Brand.GradientEnd];
            var t = onLight ? "L" : "D";
            static string Frames(string name, string property, IReadOnlyList<string> colors)
            {
                var sb = new System.Text.StringBuilder($"@keyframes {name}{{");
                for (var i = 0; i <= colors.Count; i++)
                    sb.Append(MarkSpec.F($"{i * 100.0 / colors.Count:0.##}%{{{property}:{colors[i % colors.Count]}}}"));
                return sb.Append('}').ToString();
            }
            var start = scenes;
            var end = scenes.Skip(scenes.Length - 1).Concat(scenes.Take(scenes.Length - 1)).ToArray(); // one step behind
            var node = new[] { Brand.Accent }.Concat(scenes.Skip(1)).ToArray();
            const string timing = "32s linear infinite";
            return "<style>" +
                   Frames($"a{t}", "stop-color", start) + Frames($"b{t}", "stop-color", end) +
                   Frames($"n{t}", "stop-color", node) + Frames($"f{t}", "fill", node) +
                   $"#lockbar{t} stop:first-child{{animation:a{t} {timing}}}#lockbar{t} stop:last-child{{animation:b{t} {timing}}}" +
                   $"#glow{t} stop{{animation:n{t} {timing}}}circle[fill=\"{Brand.Accent}\"]{{animation:f{t} {timing}}}" +
                   "@media (prefers-reduced-motion:reduce){stop,circle{animation:none!important}}" +
                   "</style>";
        }

        /// <summary>GitHub social preview 1280×640 (SPEC §14.2): dark ground, soft brand light, lockup and tagline.</summary>
        public string SocialPreview(string fontsDir)
        {
            const double w = 1280, h = 640;
            var (body, defs, lw, lh) = HorizontalParts(false, null, 0, 0);
            var k = 720 / lw;
            var x = (w - lw * k) / 2;
            var y = 250 - lh * k / 2;
            var (tagPath, tagWidth) = Wordmark.TextOutline(Path.Combine(fontsDir, "Sora-Regular.ttf"), "The open DualSense companion for Windows", 34);
            defs +=
                $"<radialGradient id=\"lightA\" cx=\"0.22\" cy=\"0.18\" r=\"0.6\"><stop offset=\"0\" stop-color=\"{Brand.GradientStart}\" stop-opacity=\"0.20\"/><stop offset=\"1\" stop-color=\"{Brand.GradientStart}\" stop-opacity=\"0\"/></radialGradient>" +
                $"<radialGradient id=\"lightB\" cx=\"0.85\" cy=\"0.92\" r=\"0.55\"><stop offset=\"0\" stop-color=\"{Brand.GradientEnd}\" stop-opacity=\"0.16\"/><stop offset=\"1\" stop-color=\"{Brand.GradientEnd}\" stop-opacity=\"0\"/></radialGradient>";
            var ground = $"<rect width=\"1280\" height=\"640\" fill=\"{Brand.BgBase}\"/><rect width=\"1280\" height=\"640\" fill=\"url(#lightA)\"/><rect width=\"1280\" height=\"640\" fill=\"url(#lightB)\"/>";
            var tag = MarkSpec.F($"<g transform=\"translate({(w - tagWidth) / 2:0.##} 430)\"><path d=\"{tagPath}\" fill=\"#A9B0C0\"/></g>");
            return MarkSvg.Doc(0, defs, ground + MarkSpec.F($"<g transform=\"translate({x:0.##} {y:0.##}) scale({k:0.####})\">{body}</g>") + tag, w, h);
        }

        private (string Defs, string Body) MarkGroup(double x, double y, double scale, bool onLight, string? mono)
        {
            var id = "lockbar" + (onLight ? "L" : "D") + (mono is null ? "" : "M");
            var defs = mono is null ? mark.GradientDef(id) : "";
            var body = MarkSpec.F($"<g transform=\"translate({x:0.###} {y:0.###}) scale({scale:0.#####})\">") +
                       mark.Body(mono ?? $"url(#{id})", mono ?? (onLight ? Brand.PadOnLight : Brand.PadOnDark)) + "</g>";
            return (defs, body);
        }
    }
}
