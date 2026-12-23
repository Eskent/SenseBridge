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

/// <summary>Reads the process token's elevation and integrity level (Windows).</summary>
public static partial class Elevation
{
    private const int TokenQuery = 0x0008;
    private const int TokenElevationTypeClass = 18, TokenElevationClass = 20, TokenIntegrityLevelClass = 25;
    private const int ElevationTypeDefault = 1, ElevationTypeFull = 2;
    private const int ProcessQueryLimitedInformation = 0x1000;

    /// <summary>The integrity level of an ordinary program. Sandboxed ones (Low, Untrusted) are below it.</summary>
    public const int MediumIntegrity = 0x2000;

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

    /// <summary>
    /// The integrity level of a process (0x1000 Low, 0x2000 Medium, 0x3000 High), or null when it cannot be read.
    /// SenseBridge's pipe ends use it so that a sandboxed program named like SenseBridge is still refused.
    /// </summary>
    public static unsafe int? IntegrityOf(int processId)
    {
        if (!OperatingSystem.IsWindows() || processId <= 0) return null;
        var process = OpenProcess(ProcessQueryLimitedInformation, false, (uint)processId);
        if (process == 0) return null;
        try
        {
            if (!OpenProcessToken(process, TokenQuery, out var token)) return null;
            try
            {
                const int Size = 64;
                var buffer = stackalloc byte[Size];
                if (!GetTokenInformationBytes(token, TokenIntegrityLevelClass, buffer, Size, out _)) return null;
                // TOKEN_MANDATORY_LABEL: a pointer to a SID in this buffer; the level is the SID's last sub-authority.
                var sid = *(byte**)buffer;
                if (sid < buffer || sid + 8 > buffer + Size) return null;
                var count = sid[1];
                if (count == 0 || sid + 8 + 4 * count > buffer + Size) return null;
                return *(int*)(sid + 8 + 4 * (count - 1));
            }
            finally
            {
                CloseHandle(token);
            }
        }
        finally
        {
            CloseHandle(process);
        }
    }

    /// <summary>
    /// The full path of a process's executable, or null when it cannot be read (gone, or its process object refuses a
    /// limited query). Needs only PROCESS_QUERY_LIMITED_INFORMATION, which an ordinary process grants its own user.
    /// </summary>
    public static unsafe string? ImagePathOf(int processId)
    {
        if (!OperatingSystem.IsWindows() || processId <= 0) return null;
        var process = OpenProcess(ProcessQueryLimitedInformation, false, (uint)processId);
        if (process == 0) return null;
        try
        {
            const int Capacity = 1024;
            var buffer = stackalloc char[Capacity];
            var size = Capacity;
            return QueryFullProcessImageNameW(process, 0, buffer, ref size) ? new string(buffer, 0, size) : null;
        }
        finally
        {
            CloseHandle(process);
        }
    }

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentProcess();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool QueryFullProcessImageNameW(nint process, int flags, char* buffer, ref int size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint OpenProcess(int access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);

    [LibraryImport("advapi32.dll", EntryPoint = "GetTokenInformation", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetTokenInformationBytes(nint token, int infoClass, byte* buffer, int length, out int returned);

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
