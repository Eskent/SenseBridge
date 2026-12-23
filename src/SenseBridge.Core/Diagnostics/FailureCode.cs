using System.ComponentModel;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace SenseBridge.Diagnostics;

/// <summary>
/// A stable code for why something failed, so the window can say in its own language what happened and what to do.
/// The system's own message (English, technical) goes to the log, not to the screen.
/// </summary>
public static class FailureCode
{
    public const string Timeout = "timeout";
    public const string Refused = "refused";
    public const string Port = "port";
    public const string AudioBusy = "audio-busy";
    public const string AudioGone = "audio-gone";
    public const string Denied = "denied";
    public const string Unknown = "unknown";

    // Core Audio (audioclient.h) and Win32 results.
    private const int AudclntDeviceInUse = unchecked((int)0x8889000A);
    private const int AudclntDeviceInvalidated = unchecked((int)0x88890004);
    private const int EAccessDenied = unchecked((int)0x80070005);
    private const int ErrorAccessDenied = 5;

    public static string Of(Exception ex)
    {
        ArgumentNullException.ThrowIfNull(ex);
        return ex switch
        {
            TimeoutException => Timeout,
            SocketException => Port,
            COMException { HResult: AudclntDeviceInUse } => AudioBusy,
            COMException { HResult: AudclntDeviceInvalidated } => AudioGone,
            COMException { HResult: EAccessDenied } or UnauthorizedAccessException => Denied,
            Win32Exception { NativeErrorCode: ErrorAccessDenied } => Denied,
            Win32Exception => Refused,
            _ => Unknown,
        };
    }
}
