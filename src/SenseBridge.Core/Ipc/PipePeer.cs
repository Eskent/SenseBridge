namespace SenseBridge.Ipc;

/// <summary>
/// The process at the other end of SenseBridge's pipe, checked the same way by the host (its client) and by the window
/// and the CLI (their server).
/// </summary>
public static class PipePeer
{
    /// <summary>
    /// The process runs one of <paramref name="images"/> (file names without ".exe") and is not sandboxed (integrity
    /// Medium or higher). On Windows anything that cannot be read means no: a process can make its own details unreadable
    /// to others, and that must not let it through. Never throws. <paramref name="path"/> is its image path when read.
    /// </summary>
    public static bool IsTrusted(int processId, out string? path, params string[] images)
    {
        ArgumentNullException.ThrowIfNull(images);
        path = null;
        if (!OperatingSystem.IsWindows()) return true; // the pipe is limited to this user; there is nothing more to read
        if (processId <= 0) return false;
        path = Elevation.ImagePathOf(processId);
        if (path is null) return false;
        var name = Path.GetFileNameWithoutExtension(path);
        if (!images.Any(image => image.Equals(name, StringComparison.OrdinalIgnoreCase))) return false;
        return Elevation.IntegrityOf(processId) is >= Elevation.MediumIntegrity;
    }
}
