using System.Globalization;
using System.Text;
using SenseBridge.Theming;

namespace SenseBridge.BrandGen;

/// <summary>
/// The brand board: one HTML page with every generated asset at real size and zoomed, tray states, lockups,
/// banners and the colour tokens with their measured contrast. Written to assets/brand/brand-preview.html.
/// </summary>
internal static class Board
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string Build(string brandDir, Dictionary<string, Rgb> tokens, Lockups lockups, Wordmark wm)
    {
        string Svg(string file) => StripXmlHeader(File.ReadAllText(Path.Combine(brandDir, file)));
        string PngData(string svg, int w, int h) => "data:image/png;base64," + Convert.ToBase64String(Render.Png(svg, w, h));
        string IcoFrame(string file, int px) => PngData(Svg(file), px, px);

        var sb = new StringBuilder();
        sb.Append("""
<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1, viewport-fit=cover">
<title>SenseBridge brand board</title>
<style>
/* Review board for the final brand. Dark-only by design (the brand is dark-first); light tiles are content. */
:root {
  color-scheme: dark;
  --bg: #0B0D12; --s1: #14171F; --s2: #1B1F29; --s3: #232836;
  --stroke: rgba(255,255,255,.07); --text: #F2F4F8; --text2: #A9B0C0; --text3: #8A92A4;
  --ok: #3DD68C; --bad: #FF5C6C; --light: #F4F5F8;
  --ui: "Segoe UI Variable Text", "Segoe UI", system-ui, sans-serif;
  --display: "Segoe UI Variable Display", "Segoe UI", system-ui, sans-serif;
  --mono: "Cascadia Mono", Consolas, ui-monospace, monospace;
}
* { box-sizing: border-box; }
html, body { background: var(--bg); color: var(--text); }
body { margin: 0; font: 14px/20px var(--ui); padding-inline: 24px; padding-block: 40px 80px; }
.wrap { max-width: 1160px; margin: 0 auto; display: grid; gap: 48px; }
h1 { font: 600 40px/52px var(--display); margin: 0; letter-spacing: -.01em; text-wrap: balance; }
h2 { font: 600 20px/28px var(--display); margin: 0; }
h3 { font: 600 12px/16px var(--ui); margin: 0; color: var(--text3); letter-spacing: .04em; text-transform: uppercase; }
p { margin: 0; color: var(--text2); max-width: 70ch; }
section { display: grid; gap: 16px; padding-top: 28px; border-top: 1px solid var(--stroke); }
.grid2 { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 16px; }
.panel { background: var(--s1); border: 1px solid var(--stroke); border-radius: 16px; padding: 20px;
  box-shadow: inset 0 1px 0 rgba(255,255,255,.05); display: grid; gap: 14px; min-width: 0; }
.panel.light { background: var(--light); color: #151820; border-color: rgba(0,0,0,.06); box-shadow: none; }
.panel.light h3 { color: #5D6475; }
.stage { display: grid; place-items: center; min-height: 220px; }
.stage img, .stage svg { max-width: 100%; height: auto; }
.row { display: flex; flex-wrap: wrap; gap: 20px; align-items: flex-end; }
figure { margin: 0; display: grid; gap: 6px; justify-items: center; }
figcaption { font: 12px/16px var(--mono); color: var(--text3); font-variant-numeric: tabular-nums; }
.panel.light figcaption { color: #5D6475; }
.zoom { image-rendering: pixelated; }
.tray { width: 100%; border-collapse: collapse; font-variant-numeric: tabular-nums; }
.tray th, .tray td { padding: 10px 8px; text-align: left; border-bottom: 1px solid var(--stroke); vertical-align: middle; }
.tray th { font: 600 12px/16px var(--ui); color: var(--text3); }
.taskbar-dark { background: #1C1F26; border-radius: 8px; padding: 8px; display: inline-flex; gap: 10px; align-items: center; }
.taskbar-light { background: #E9ECF2; border-radius: 8px; padding: 8px; display: inline-flex; gap: 10px; align-items: center; }
.clear { outline: 1px dashed rgba(166,107,255,.6); display: inline-block; line-height: 0; }
.github-dark { background: #0d1117; border-radius: 12px; padding: 12px; }
.github-light { background: #ffffff; border-radius: 12px; padding: 12px; }
.swatches { display: grid; grid-template-columns: repeat(auto-fill, minmax(150px, 1fr)); gap: 10px; }
.sw { border-radius: 12px; border: 1px solid var(--stroke); overflow: hidden; background: var(--s1); }
.sw b { display: block; height: 56px; }
.sw span { display: block; padding: 8px 10px; font: 12px/16px var(--mono); color: var(--text2); }
table.contrast { border-collapse: collapse; width: 100%; font: 13px/18px var(--ui); font-variant-numeric: tabular-nums; }
table.contrast td, table.contrast th { padding: 8px; border-bottom: 1px solid var(--stroke); text-align: left; }
.pill { display: inline-block; padding: 2px 8px; border-radius: 999px; font: 600 12px/16px var(--ui); }
.pill.ok { background: rgba(61,214,140,.14); color: var(--ok); }
.pill.bad { background: rgba(255,92,108,.14); color: var(--bad); }
.accent-demo { display: grid; grid-template-columns: repeat(auto-fill, minmax(170px, 1fr)); gap: 10px; }
.accent-demo div { background: var(--s1); border: 1px solid var(--stroke); border-radius: 12px; padding: 10px; display: grid; gap: 8px; }
.chip { height: 28px; border-radius: 8px; display: grid; place-items: center; font: 600 12px/16px var(--ui); }
code { font-family: var(--mono); color: var(--text); }
@media (max-width: 860px) { .grid2 { grid-template-columns: 1fr; } .tray { font-size: 12px; } }
</style>
</head>
<body>
<div class="wrap">
<header style="display:grid;gap:12px">
  <h3>SenseBridge · brand · final</h3>
  <h1>The Touch Bridge mark, icons and tokens</h1>
  <p>Everything on this page is built from code by one command (<code>tools/build-brand.ps1</code>): SVG sources, PNG and ICO.
  Small sizes are drawn separately on the pixel grid, so each real size sits next to a ×4 zoom.
  The lettering is Sora converted to outlines, so nothing depends on installed fonts.</p>
</header>
""");

        // App icon
        sb.Append("<section><h2>App icon</h2><div class=\"grid2\"><div class=\"panel\"><h3>256 px</h3><div class=\"stage\">")
          .Append(Svg("app-icon.svg")).Append("</div></div><div class=\"panel\"><h3>Sizes in app.ico (real pixels and ×4)</h3><div class=\"row\">");
        foreach (var px in new[] { 16, 20, 24, 32, 48, 64 })
        {
            var file = px <= 32 ? $"app-icon-{px}.svg" : "app-icon.svg";
            var data = IcoFrame(file, px);
            sb.Append(Inv, $"<figure><img src=\"{data}\" width=\"{px}\" height=\"{px}\" alt=\"{px} px\"><figcaption>{px}</figcaption></figure>");
        }
        sb.Append("</div><div class=\"row\">");
        foreach (var px in new[] { 16, 20, 24, 32 })
        {
            var data = IcoFrame($"app-icon-{px}.svg", px);
            sb.Append(Inv, $"<figure><img class=\"zoom\" src=\"{data}\" width=\"{px * 4}\" height=\"{px * 4}\" alt=\"{px} px ×4\"><figcaption>{px} ×4</figcaption></figure>");
        }
        sb.Append("</div></div></div></section>");

        // Mark
        sb.Append("<section><h2>Mark</h2><p>A bar of light (the lightbar) above the touchpad; in the middle the light breaks into a haptic pulse.</p><div class=\"grid2\">")
          .Append("<div class=\"panel\"><h3>On dark</h3><div class=\"stage\">").Append(SizeSvg(Svg("mark.svg"), 220)).Append("</div></div>")
          .Append("<div class=\"panel light\"><h3>On light</h3><div class=\"stage\">").Append(SizeSvg(Svg("mark-on-light.svg"), 220)).Append("</div></div>")
          .Append("<div class=\"panel\"><h3>Small sizes: 32 has one hump, 24/20/16 have no wave</h3><div class=\"row\">");
        foreach (var px in new[] { 32, 24, 20, 16 })
        {
            var data = PngData(Svg($"mark-{px}.svg"), px, px);
            sb.Append(Inv, $"<figure><img src=\"{data}\" width=\"{px}\" height=\"{px}\" alt=\"\"><figcaption>{px}</figcaption></figure>")
              .Append(Inv, $"<figure><img class=\"zoom\" src=\"{data}\" width=\"{px * 4}\" height=\"{px * 4}\" alt=\"\"><figcaption>×4</figcaption></figure>");
        }
        sb.Append("</div></div><div class=\"panel\"><h3>Monochrome</h3><div class=\"row\">")
          .Append("<div class=\"taskbar-dark\">").Append(SizeSvg(Svg("mark-mono-white.svg"), 96)).Append("</div>")
          .Append("<div class=\"taskbar-light\">").Append(SizeSvg(Svg("mark-mono-black.svg"), 96)).Append("</div>")
          .Append("</div></div></div></section>");

        // Tray
        sb.Append("<section><h2>Tray icon states</h2><p>Windows uses 16 px at 100 % scaling, 20 at 125 %, 24 at 150 % and 32 at 200 %.</p><div class=\"panel\" style=\"overflow-x:auto\"><table class=\"tray\"><tr><th>State</th><th>Dark taskbar</th><th>Light taskbar</th><th>×4 zoom (16 px)</th></tr>");
        var labels = new (string File, string Label)[]
        {
            ("none", "No controller"), ("usb", "USB"), ("bt", "Bluetooth"),
            ("usb-virtual", "Virtual DualSense (USB)"), ("bt-virtual", "Virtual DualSense (BT)"),
            ("usb-low", "Battery ≤ 15 % (USB)"), ("bt-low", "Battery ≤ 15 % (BT)"),
        };
        foreach (var (file, label) in labels)
        {
            sb.Append(Inv, $"<tr><td>{label}</td>");
            foreach (var theme in new[] { "dark", "light" })
            {
                sb.Append(Inv, $"<td><span class=\"taskbar-{theme}\">");
                foreach (var px in new[] { 16, 20, 24, 32 })
                    sb.Append(Inv, $"<img src=\"{PngData(TraySvg(file, theme, px), px, px)}\" width=\"{px}\" height=\"{px}\" alt=\"\">");
                sb.Append("</span></td>");
            }
            sb.Append(Inv, $"<td><span class=\"taskbar-dark\"><img class=\"zoom\" src=\"{PngData(TraySvg(file, "dark", 16), 16, 16)}\" width=\"64\" height=\"64\" alt=\"\"></span> ")
              .Append(Inv, $"<span class=\"taskbar-light\"><img class=\"zoom\" src=\"{PngData(TraySvg(file, "light", 16), 16, 16)}\" width=\"64\" height=\"64\" alt=\"\"></span></td></tr>");
        }
        sb.Append("</table></div></section>");

        // Wordmark & lockups
        sb.Append("<section><h2>Wordmark and lockups</h2><p>Sora: “Sense” 600, “Bridge” 400, tracking −1 %. The dot over the “i” is a glowing node in the accent colour. The dashed line is the clear space (2 node diameters).</p><div class=\"grid2\">")
          .Append("<div class=\"panel\"><h3>Horizontal, on dark</h3><div class=\"stage\"><span class=\"clear\">").Append(SizeSvg(Svg("logo.svg"), 480)).Append("</span></div></div>")
          .Append("<div class=\"panel light\"><h3>Horizontal, on light</h3><div class=\"stage\"><span class=\"clear\">").Append(SizeSvg(Svg("logo-on-light.svg"), 480)).Append("</span></div></div>")
          .Append("<div class=\"panel\"><h3>Stacked</h3><div class=\"stage\">").Append(SizeSvg(Svg("logo-stacked.svg"), 300)).Append("</div></div>")
          .Append("<div class=\"panel light\"><h3>Stacked, on light</h3><div class=\"stage\">").Append(SizeSvg(Svg("logo-stacked-on-light.svg"), 300)).Append("</div></div>")
          .Append("<div class=\"panel\"><h3>Minimum size: 96 px wide</h3><div class=\"stage\" style=\"min-height:80px\">").Append(SizeSvg(Svg("logo.svg"), 96)).Append("</div></div>")
          .Append("<div class=\"panel\"><h3>Monochrome</h3><div class=\"stage\" style=\"min-height:120px;gap:12px\">").Append(SizeSvg(Svg("logo-mono-white.svg"), 300))
          .Append("<div class=\"github-light\">").Append(SizeSvg(Svg("logo-mono-black.svg"), 300)).Append("</div></div></div>")
          .Append("</div></section>");

        // Banners & social
        sb.Append("<section><h2>README and GitHub</h2><div class=\"panel\"><h3>Banner, GitHub dark theme</h3><div class=\"github-dark\">")
          .Append(SizeSvg(Svg("readme-banner-dark.svg"), 1100)).Append("</div><h3>Banner, GitHub light theme</h3><div class=\"github-light\">")
          .Append(SizeSvg(Svg("readme-banner-light.svg"), 1100)).Append("</div><h3>Social preview 1280 × 640</h3>")
          .Append("<img src=\"data:image/png;base64,").Append(Convert.ToBase64String(File.ReadAllBytes(Path.Combine(brandDir, "social-preview.png"))))
          .Append("\" alt=\"Social preview\" style=\"width:100%;border-radius:12px;border:1px solid var(--stroke)\"></div></section>");

        // Tokens
        sb.Append("<section><h2>Colours (dark theme tokens)</h2><div class=\"swatches\">");
        foreach (var (key, c) in tokens)
        {
            sb.Append(Inv, $"<div class=\"sw\"><b style=\"background:{Css(c)}\"></b><span>{key.Replace("Color.", "", StringComparison.Ordinal)}<br>{c}</span></div>");
        }
        sb.Append("</div><div class=\"panel\"><h3>Text contrast (WCAG AA ≥ 4.5 : 1), the same numbers a test checks</h3><table class=\"contrast\"><tr><th>Text</th><th>Background</th><th>Contrast</th><th></th></tr>");
        foreach (var text in new[] { "Color.Text.Primary", "Color.Text.Secondary", "Color.Text.Tertiary", "Color.Accent.Default" })
        {
            foreach (var bg in new[] { "Color.Bg.Base", "Color.Surface.1", "Color.Surface.2", "Color.Surface.3" })
            {
                var ratio = ColorMath.Contrast(tokens[text], tokens[bg]);
                var ok = ratio >= 4.5;
                sb.Append(Inv, $"<tr><td><span style=\"color:{Css(tokens[text])};background:{Css(tokens[bg])};padding:2px 8px;border-radius:6px\">{Short(text)}</span></td><td>{Short(bg)}</td><td>{ratio:0.00} : 1</td><td><span class=\"pill {(ok ? "ok" : "bad")}\">{(ok ? "AA" : "below AA")}</span></td></tr>");
            }
        }
        sb.Append("</table></div><div class=\"panel\"><h3>Dynamic accent: lightbar colour → interface accent (OKLCH, hue kept)</h3><div class=\"accent-demo\">");
        foreach (var hex in new[] { "#000040", "#0040FF", "#00C8FF", "#00FF50", "#FFC000", "#FF5000", "#FF0010", "#FF0090", "#8000FF", "#000000" })
        {
            var lightbar = Rgb.Parse(hex);
            var accent = ColorMath.AccentFromLightbar(lightbar);
            var onAccent = tokens["Color.Text.OnAccent"];
            sb.Append(Inv, $"<div><span class=\"chip\" style=\"background:{Css(lightbar)};color:#fff;border:1px solid var(--stroke)\">lightbar {hex}</span><span class=\"chip\" style=\"background:{Css(accent)};color:{Css(onAccent)}\">accent {accent}</span></div>");
        }
        sb.Append("</div><p>A lightbar that is too dark (like the default blue 0, 0, 64) is lightened to luminance 0.20: at least 3 : 1 against every surface and 4.5 : 1 for dark text on a button. A lightbar that is off gives the brand blue.</p></div></section>");

        sb.Append("""
<section><h2>Feedback</h2><p>One line: “ok”, or what to change (bar weight, pulse height, pad colour, node size, gap between mark and lettering).</p></section>
</div>
</body>
</html>
""");
        return sb.ToString();

        static string Short(string key) => key.Replace("Color.", "", StringComparison.Ordinal);
    }

    private static string TraySvg(string state, string theme, int px)
    {
        var spec = px switch { 16 => MarkSpec.Px16, 20 => MarkSpec.Px20, 24 => MarkSpec.Px24, _ => MarkSpec.Px32 with { PulseAmp = 0 } };
        var hump = px switch { 16 => 2.0, 20 => 2.5, 24 => 3.0, _ => 3.5 };
        if (state.StartsWith("bt", StringComparison.Ordinal)) spec = spec.WithHump(hump);
        var color = theme == "dark" ? "#FFFFFF" : "#1B1E26";
        var badge = state.EndsWith("virtual", StringComparison.Ordinal) ? Brand.Accent : state.EndsWith("low", StringComparison.Ordinal) ? Brand.Danger : null;
        return MarkSvg.Tray(spec, color, badge, state == "none" ? 0.45 : 1);
    }

    private static string Css(Rgb c) => c.A == 255
        ? $"#{c.R:X2}{c.G:X2}{c.B:X2}"
        : string.Create(Inv, $"rgba({c.R},{c.G},{c.B},{c.A / 255.0:0.###})");

    private static string StripXmlHeader(string svg) => svg.StartsWith("<?xml", StringComparison.Ordinal) ? svg[(svg.IndexOf("?>", StringComparison.Ordinal) + 2)..] : svg;

    /// <summary>Sets a display width on an inline SVG while keeping its viewBox (height follows the aspect ratio).</summary>
    private static string SizeSvg(string svg, int width)
    {
        var start = svg.IndexOf("<svg", StringComparison.Ordinal);
        var end = svg.IndexOf('>', start);
        var head = svg[start..end];
        head = System.Text.RegularExpressions.Regex.Replace(head, "\\s(width|height)=\"[^\"]*\"", "");
        return svg[..start] + head + string.Create(Inv, $" width=\"{width}\" style=\"max-width:100%;height:auto\"") + svg[end..];
    }
}
