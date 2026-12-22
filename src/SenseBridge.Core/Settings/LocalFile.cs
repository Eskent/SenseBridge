namespace SenseBridge.Settings;

/// <summary>
/// Paths the background process reads or writes for the window: only full paths on this PC's drives, with the
/// expected extension. A share (<c>\\server\…</c>) could leak the user's network credentials, and a device path
/// (<c>\\?\…</c>, <c>\\.\…</c>) could reach anything.
/// </summary>
public static class LocalFile
{
    public static bool Is(string? path, string extension) =>
        !string.IsNullOrEmpty(path)
        && !path.Contains('\0', StringComparison.Ordinal)
        && !path.StartsWith(@"\\", StringComparison.Ordinal)
        && !path.StartsWith("//", StringComparison.Ordinal)
        && Path.IsPathFullyQualified(path)
        && Path.GetExtension(path).Equals(extension, StringComparison.OrdinalIgnoreCase);
}
