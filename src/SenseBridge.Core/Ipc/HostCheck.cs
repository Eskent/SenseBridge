namespace SenseBridge.Ipc;

/// <summary>
/// Whether a window may work with the host it reached. Another version, or a copy started from another folder (each
/// zip unpacks into its own), is asked to quit first: it undoes its own changes on the way out, and the window starts the
/// host next to itself. The pipe name, the frame format, Hello's first field (the protocol version) and
/// <see cref="MessageType.Quit"/> never change, so every version can do this with every other.
/// </summary>
public static class HostCheck
{
    public enum Verdict
    {
        Use,
        Replace,
    }

    /// <param name="protocolVersion">Hello's first field.</param>
    /// <param name="sizesMatch">The state and output sizes in Hello match this build (read only when the protocol matches).</param>
    /// <param name="hostVersion">The host's app version from Hello, or null when the protocol differs.</param>
    /// <param name="hostDirectory">The folder of the host's exe, or null when it cannot be read.</param>
    /// <param name="ownVersion">This window's app version.</param>
    /// <param name="ownDirectory">This window's folder.</param>
    public static Verdict Decide(int protocolVersion, bool sizesMatch, string? hostVersion, string? hostDirectory,
        string ownVersion, string ownDirectory)
    {
        if (protocolVersion != IpcProtocol.Version || !sizesMatch) return Verdict.Replace;
        if (!string.Equals(hostVersion, ownVersion, StringComparison.Ordinal)) return Verdict.Replace;
        if (hostDirectory is not null && !SameDirectory(hostDirectory, ownDirectory)) return Verdict.Replace;
        return Verdict.Use;
    }

    private static bool SameDirectory(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
            StringComparison.OrdinalIgnoreCase);
}
