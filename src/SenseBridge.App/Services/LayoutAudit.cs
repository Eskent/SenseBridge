using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace SenseBridge.App.Services;

/// <summary>
/// Looks for text a person cannot read in a laid-out page: cut off by its place or with an ellipsis, or drawn over other
/// text or a control. The capture mode runs it on every page, so a small window or a longer language shows its faults
/// without anyone comparing pictures.
/// </summary>
internal static class LayoutAudit
{
    /// <summary>Less than this is rounding or the empty space of a glyph's box.</summary>
    private const double Slack = 2;

    // Owner: the drop-down list the element is a part of; its text lies on its own button by design.
    private sealed record Item(FrameworkElement Element, Rect Bounds, string Name, bool IsText, ComboBox? Owner);

    /// <summary>The faults under <paramref name="root"/>, one line each; nothing when every text is readable.</summary>
    public static IReadOnlyList<string> Find(FrameworkElement root)
    {
        ArgumentNullException.ThrowIfNull(root);
        var items = new List<Item>();
        var faults = new List<string>();
        Collect(root, root, null, items, faults);
        for (var i = 0; i < items.Count; i++)
        {
            for (var j = i + 1; j < items.Count; j++)
            {
                var (a, b) = (items[i], items[j]);
                if (!a.IsText && !b.IsText || a.Owner is not null && a.Owner == b.Owner) continue;
                var common = Rect.Intersect(a.Bounds, b.Bounds);
                if (common.IsEmpty || common.Width <= Slack || common.Height <= Slack) continue;
                // A button and its own label are one thing.
                if (a.Element.IsAncestorOf(b.Element) || b.Element.IsAncestorOf(a.Element)) continue;
                faults.Add(string.Create(CultureInfo.InvariantCulture, $"overlap {common.Width:0}x{common.Height:0}: {a.Name} | {b.Name}"));
            }
        }
        return faults;
    }

    private static void Collect(FrameworkElement root, DependencyObject node, ComboBox? owner, List<Item> items, List<string> faults)
    {
        if (node is UIElement { Visibility: not Visibility.Visible } or UIElement { Opacity: 0 }) return;
        if (node is TextBlock text)
        {
            var drawn = VisualTreeHelper.GetContentBounds(text);
            if (string.IsNullOrWhiteSpace(text.Text) && text.Inlines.Count == 0 || drawn.IsEmpty) return;
            if (IsCut(text) || IsCutAround(text, drawn, root)) faults.Add($"cut: {Quote(Words(text))}");
            items.Add(new Item(text, text.TransformToAncestor(root).TransformBounds(drawn), Quote(Words(text)), IsText: true, owner));
            return;
        }
        if (node is ButtonBase or RangeBase or TextBoxBase or ComboBox && node is FrameworkElement { ActualWidth: > 0 } control)
        {
            var bounds = control.TransformToAncestor(root).TransformBounds(new Rect(control.RenderSize));
            items.Add(new Item(control, bounds, control.GetType().Name, IsText: false, owner));
        }
        owner = node as ComboBox ?? owner;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++) Collect(root, VisualTreeHelper.GetChild(node, i), owner, items, faults);
    }

    /// <summary>The text needs more room than it got: the layout clips it, or an ellipsis replaces the rest.</summary>
    private static bool IsCut(TextBlock text)
    {
        if (LayoutInformation.GetLayoutClip(text) is { } clip &&
            (clip.Bounds.Width < text.ActualWidth - Slack || clip.Bounds.Height < text.ActualHeight - Slack)) return true;
        if (text.TextTrimming == TextTrimming.None) return false;
        var wraps = text.TextWrapping != TextWrapping.NoWrap;
        var full = new FormattedText(Words(text), CultureInfo.CurrentUICulture, text.FlowDirection,
            new Typeface(text.FontFamily, text.FontStyle, text.FontWeight, text.FontStretch), text.FontSize, Brushes.Black, null,
            TextOptions.GetTextFormattingMode(text), VisualTreeHelper.GetDpi(text).PixelsPerDip);
        if (!wraps) return full.Width > text.ActualWidth + Slack;
        // WPF's own line breaks and these differ by a fraction of a pixel.
        full.MaxTextWidth = text.ActualWidth + Slack;
        if (!double.IsNaN(text.LineHeight)) full.LineHeight = text.LineHeight;
        return full.Height > text.ActualHeight + Slack;
    }

    /// <summary>
    /// Something around the text clips it, such as a button that got less room than its label. Not a scrolled list: there the
    /// rest is one scroll away, except sideways where the list does not scroll.
    /// </summary>
    private static bool IsCutAround(TextBlock text, Rect drawn, FrameworkElement root)
    {
        for (var node = VisualTreeHelper.GetParent(text); node is Visual around && node != root; node = VisualTreeHelper.GetParent(node))
        {
            var scroll = node as ScrollContentPresenter;
            if (scroll is { CanHorizontallyScroll: true }) return false;
            if (VisualTreeHelper.GetClip(around) is not { } clip)
            {
                if (scroll is not null) return false;
                continue;
            }
            var bounds = text.TransformToAncestor(around).TransformBounds(drawn);
            var place = clip.Bounds;
            if (bounds.Left < place.Left - Slack || bounds.Right > place.Right + Slack) return true;
            if (scroll is not null) return false;
            if (bounds.Top < place.Top - Slack || bounds.Bottom > place.Bottom + Slack) return true;
        }
        return false;
    }

    private static string Words(TextBlock text) =>
        text.Text.Length > 0 ? text.Text : new System.Windows.Documents.TextRange(text.ContentStart, text.ContentEnd).Text;

    private static string Quote(string words) => "\"" + (words.Length > 60 ? words[..60] + "…" : words).ReplaceLineEndings(" ") + "\"";
}
