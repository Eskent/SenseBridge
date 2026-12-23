namespace SenseBridge.Settings;

/// <summary>
/// Paths the background process reads or writes for the window: only a drive letter on one of this PC's own disks,
/// with the expected extension. A share (<c>\\server\…</c>, a mapped network drive, <c>\??\UNC\…</c>) could leak
/// the user's network credentials, and a device path (<c>\\?\…</c>, <c>\\.\…</c>, <c>\??\…</c>) could reach anything.
/// </summary>
public static class LocalFile
{
    public static bool Is(string? path, string extension)
    {
        // "X:\" or "X:/" first: every share, device and extended form starts with a slash instead.
        if (string.IsNullOrEmpty(path) || path.Contains('\0', StringComparison.Ordinal) || path.Length < 4 ||
            !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] is not ('\\' or '/'))
            return false;
        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
        if (full.Length < 4 || full[1] != ':' || full[2] != '\\' ||
            !Path.GetExtension(full).Equals(extension, StringComparison.OrdinalIgnoreCase))
            return false;
        try
        {
            return new DriveInfo(full[..3]).DriveType is DriveType.Fixed or DriveType.Removable or DriveType.CDRom or DriveType.Ram;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
