using System.Windows;
using System.Windows.Controls;

namespace SenseBridge.App.Controls;

/// <summary>
/// Tiles in equal columns that fill the width: as many columns as fit at <see cref="MinTileWidth"/> (at most
/// <see cref="MaxColumns"/>), all tiles as tall as the tallest one. Longer translations get the spare width instead
/// of being cut off, and rows end flush with the card edge instead of leaving a ragged gap.
/// </summary>
public sealed class TileGrid : Panel
{
    public static readonly DependencyProperty MinTileWidthProperty = DependencyProperty.Register(
        nameof(MinTileWidth), typeof(double), typeof(TileGrid), new FrameworkPropertyMetadata(140.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty MaxColumnsProperty = DependencyProperty.Register(
        nameof(MaxColumns), typeof(int), typeof(TileGrid), new FrameworkPropertyMetadata(int.MaxValue, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty SpacingProperty = DependencyProperty.Register(
        nameof(Spacing), typeof(double), typeof(TileGrid), new FrameworkPropertyMetadata(10.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public double MinTileWidth
    {
        get => (double)GetValue(MinTileWidthProperty);
        set => SetValue(MinTileWidthProperty, value);
    }

    public int MaxColumns
    {
        get => (int)GetValue(MaxColumnsProperty);
        set => SetValue(MaxColumnsProperty, value);
    }

    public double Spacing
    {
        get => (double)GetValue(SpacingProperty);
        set => SetValue(SpacingProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var count = InternalChildren.Count;
        if (count == 0) return default;
        var width = double.IsInfinity(availableSize.Width) ? count * (MinTileWidth + Spacing) - Spacing : availableSize.Width;
        var (columns, tile) = Layout(width);
        var height = 0.0;
        foreach (UIElement child in InternalChildren)
        {
            child.Measure(new Size(tile, double.PositiveInfinity));
            height = Math.Max(height, child.DesiredSize.Height);
        }
        var rows = (count + columns - 1) / columns;
        return new Size(width, rows * height + (rows - 1) * Spacing);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var count = InternalChildren.Count;
        if (count == 0) return finalSize;
        var (columns, tile) = Layout(finalSize.Width);
        var height = 0.0;
        foreach (UIElement child in InternalChildren) height = Math.Max(height, child.DesiredSize.Height);
        for (var i = 0; i < count; i++)
        {
            var (row, column) = Math.DivRem(i, columns);
            InternalChildren[i].Arrange(new Rect(column * (tile + Spacing), row * (height + Spacing), tile, height));
        }
        return finalSize;
    }

    /// <summary>Columns that fit, and the tile width that fills them. A short list keeps its slots instead of stretching.</summary>
    private (int Columns, double Tile) Layout(double width)
    {
        var columns = Math.Clamp((int)Math.Floor((width + Spacing) / (MinTileWidth + Spacing)), 1, Math.Max(1, MaxColumns));
        return (columns, Math.Max(0, (width - (columns - 1) * Spacing) / columns));
    }
}
