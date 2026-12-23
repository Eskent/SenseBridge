using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SenseBridge.Ipc;

/// <summary>Which process is at the other end of a named pipe (Windows).</summary>
public static partial class PipeOwner
{
    /// <summary>The id of the process serving the pipe, or 0 when it cannot be told.</summary>
    public static int ServerProcessId(SafePipeHandle pipe) =>
        OperatingSystem.IsWindows() && GetNamedPipeServerProcessId(pipe, out var id) ? (int)id : 0;

    /// <summary>The id of the process that connected to the pipe, or 0 when it cannot be told.</summary>
    public static int ClientProcessId(SafePipeHandle pipe) =>
        OperatingSystem.IsWindows() && GetNamedPipeClientProcessId(pipe, out var id) ? (int)id : 0;

    /// <summary>
    /// Whether anyone serves a pipe of this name, at once. Connecting with a timeout would wait all of it when nobody
    /// does (the window's cold start spent 300 ms there before it started the host).
    /// </summary>
    public static bool Exists(string pipeName)
    {
        if (!OperatingSystem.IsWindows()) return true;
        // ERROR_FILE_NOT_FOUND: no such pipe. Busy or anything else: it is there, let the connect find out.
        return WaitNamedPipe($@"\\.\pipe\{pipeName}", 1) || Marshal.GetLastPInvokeError() != 2;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "WaitNamedPipeW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WaitNamedPipe(string name, uint timeoutMs);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);
}
