using System.Runtime.InteropServices;

namespace SenseBridge;

/// <summary>How the current process runs with respect to administrator rights.</summary>
public enum ElevationKind
{
    /// <summary>Normal rights (the usual case, or a non-admin account).</summary>
    Normal = 0,

    /// <summary>
    /// Started with "Run as administrator" (UAC token type Full). SenseBridge then reads files an ordinary program can
    /// write and types into administrator windows: it asks to be started normally.
    /// </summary>
    AskedFor,

    /// <summary>
    /// The account has no normal-rights token at all (UAC off, the built-in Administrator, Windows Sandbox): there is no
    /// boundary to keep, so SenseBridge runs and says so once.
    /// </summary>
    AlwaysAdmin,
}

/// <summary>Reads the process token's elevation (Windows).</summary>
public static partial class Elevation
{
    private const int TokenQuery = 0x0008;
    private const int TokenElevationTypeClass = 18, TokenElevationClass = 20;
    private const int ElevationTypeDefault = 1, ElevationTypeFull = 2;

    public static ElevationKind Current { get; } = Read();

    private static ElevationKind Read()
    {
        if (!OperatingSystem.IsWindows()) return ElevationKind.Normal;
        if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out var token)) return ElevationKind.Normal;
        try
        {
            if (!GetTokenInformation(token, TokenElevationTypeClass, out var type, sizeof(int), out _)) return ElevationKind.Normal;
            if (type == ElevationTypeFull) return ElevationKind.AskedFor;
            return type == ElevationTypeDefault && GetTokenInformation(token, TokenElevationClass, out var elevated, sizeof(int), out _) && elevated != 0
                ? ElevationKind.AlwaysAdmin
                : ElevationKind.Normal;
        }
        finally
        {
            CloseHandle(token);
        }
    }

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentProcess();

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(nint process, int access, out nint token);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetTokenInformation(nint token, int infoClass, out int value, int length, out int returned);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);
}
