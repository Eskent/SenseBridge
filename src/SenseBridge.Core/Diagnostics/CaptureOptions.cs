using System.Globalization;

namespace SenseBridge.Diagnostics;

/// <summary>
/// The window's capture mode for developers (<c>--demo --capture DIR</c>): it walks every page in each language, window
/// size and scale and saves a PNG of each, without showing the window. For reviewing the interface, the design and the
/// README; demo only, so no real device data ends up in a picture.
/// </summary>
/// <param name="Directory">Where the pictures go: <c>DIR\&lt;language&gt;\&lt;width&gt;x&lt;height&gt;\&lt;page&gt;@&lt;scale&gt;x.png</c>.</param>
/// <param name="Languages">Interface languages ("en", "uk", "pseudo").</param>
/// <param name="Sizes">Window sizes in device-independent pixels (the window keeps its minimum size).</param>
/// <param name="Scales">Display scales the pictures are drawn at (1 = 100 %, 1.5 = 150 %).</param>
public sealed record CaptureOptions(string Directory, IReadOnlyList<string> Languages, IReadOnlyList<(int Width, int Height)> Sizes,
    IReadOnlyList<double> Scales)
{
    /// <summary>The smallest window, the usual one, and a full-HD screen at 100 % and 150 %.</summary>
    public static IReadOnlyList<(int Width, int Height)> DefaultSizes { get; } = [(1040, 660), (1360, 900), (1920, 1040), (1280, 680)];

    /// <summary>
    /// Reads <c>--capture DIR [--capture-langs en,uk] [--capture-sizes 1360x900,…] [--capture-scales 1,1.5]</c>; null without
    /// <c>--capture</c>. Throws <see cref="FormatException"/> for values that do not parse.
    /// </summary>
    public static CaptureOptions? Parse(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var dir = Value("--capture");
        if (dir is null) return null;
        var languages = List(Value("--capture-langs") ?? "en,uk");
        var sizes = Value("--capture-sizes") is { } s ? [.. List(s).Select(ParseSize)] : DefaultSizes;
        var scales = Value("--capture-scales") is { } k ? [.. List(k).Select(ParseScale)] : new List<double> { 1 };
        return new CaptureOptions(Path.GetFullPath(dir), languages, sizes, scales);

        string? Value(string name)
        {
            for (var i = 0; i < args.Count - 1; i++)
                if (args[i] == name) return args[i + 1];
            return null;
        }
    }

    private static List<string> List(string value) =>
        [.. value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];

    private static (int, int) ParseSize(string value)
    {
        var parts = value.Split('x', 'X');
        if (parts.Length != 2 || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var w) ||
            !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var h) || w is < 200 or > 8000 || h is < 200 or > 8000)
            throw new FormatException($"'{value}' is not a window size like 1360x900.");
        return (w, h);
    }

    private static double ParseScale(string value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var scale) && scale is >= 0.5 and <= 4
            ? scale
            : throw new FormatException($"'{value}' is not a scale like 1.5.");
}
