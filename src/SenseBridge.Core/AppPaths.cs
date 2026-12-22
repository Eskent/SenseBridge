namespace SenseBridge;

/// <summary>
/// Where SenseBridge keeps its files and how its processes find each other.
/// Setting <c>SENSEBRIDGE_HOME</c> moves settings and data into that folder and gives the instance its own pipe and
/// mutex names, so it runs side by side with a normal install (test runs now, a portable mode later).
/// The window passes its environment to the host it starts, so both agree.
/// </summary>
public static class AppPaths
{
    public const string HomeVariable = "SENSEBRIDGE_HOME";

    private static readonly string? Home =
        Environment.GetEnvironmentVariable(HomeVariable) is { Length: > 0 } home ? Path.GetFullPath(home) : null;

    /// <summary>True when <c>SENSEBRIDGE_HOME</c> is set.</summary>
    public static bool IsIsolated => Home is not null;

    /// <summary>Settings and profiles (roaming): %APPDATA%\SenseBridge by default.</summary>
    public static string SettingsDirectory { get; } = Home is null
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SenseBridge")
        : Path.Combine(Home, "settings");

    /// <summary>Logs, crash reports, the rollback journal and recordings: %LOCALAPPDATA%\SenseBridge by default.</summary>
    public static string DataDirectory { get; } = Home is null
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SenseBridge")
        : Path.Combine(Home, "data");

    /// <summary>Suffix for pipe and mutex names: the Windows user, plus a hash of the home folder when isolated.</summary>
    public static string InstanceName { get; } = Environment.UserName + (Home is null
        ? ""
        : "." + Fnv1a(Home.ToUpperInvariant()).ToString("X8", System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>Held by the running host for its whole life: one host per instance.</summary>
    public static string HostMutexName => $@"Local\SenseBridge.Host.{InstanceName}";

    /// <summary>Whether a host of this instance runs now (of any version: the name never changes).</summary>
    public static bool IsHostRunning()
    {
        try
        {
            if (!Mutex.TryOpenExisting(HostMutexName, out var mutex)) return false;
            mutex.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true; // it exists, created by an elevated host
        }
    }

    private static uint Fnv1a(string s)
    {
        var h = 2166136261u;
        foreach (var ch in s)
        {
            h ^= ch;
            h *= 16777619u;
        }
        return h;
    }
}
