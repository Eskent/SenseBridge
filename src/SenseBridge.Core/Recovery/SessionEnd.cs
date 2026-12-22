using System.Diagnostics;
using System.Runtime.InteropServices;
using Serilog;

namespace SenseBridge.Recovery;

/// <summary>
/// A Windows sign-out, restart or shutdown leaves the system as it was (HidHide's lists, a muted microphone). Windows
/// asks first (<c>WM_QUERYENDSESSION</c>) and may still cancel; only <c>WM_ENDSESSION</c> with <c>wParam = TRUE</c> says
/// the session really ends, so the journal is reverted then, synchronously, before the window procedure returns:
/// Windows ends the process soon after, within about 5 seconds.
/// </summary>
public sealed class SessionEnd(SystemJournal journal)
{
    /// <summary>Whether the session end was handled (the journal was reverted).</summary>
    public bool Ended { get; private set; }

    /// <summary>Windows asks whether the session may end: always yes, and nothing is undone yet.</summary>
    public static bool OnQuery() => true;

    /// <summary><c>WM_ENDSESSION</c>: <paramref name="ending"/> is its wParam. Undoes every change when the session ends.</summary>
    public void OnEnd(bool ending)
    {
        if (!ending || Ended) return;
        Ended = true;
        var watch = Stopwatch.StartNew();
        var (reverted, failed) = journal.RevertAll("the Windows session ends");
        Log.Information("Session ends: {Reverted} change(s) undone, {Failed} left, in {Ms} ms", reverted, failed, watch.ElapsedMilliseconds);
    }
}

/// <summary>
/// Which Windows session has the screen (fast user switching, remote desktop). A session that leaves the console must
/// leave the PC as it was for the user who takes over; locking the screen (Win+L) does not count.
/// </summary>
public static partial class SessionNotifications
{
    public const int WmWtsSessionChange = 0x02B1;
    private const int ConsoleConnect = 1, ConsoleDisconnect = 2, RemoteConnect = 3, RemoteDisconnect = 4;

    /// <summary>What a <c>WM_WTSSESSION_CHANGE</c> means here: true = this session left the screen, false = it came back, null = neither.</summary>
    public static bool? Left(nint wParam) => (int)wParam switch
    {
        ConsoleDisconnect or RemoteDisconnect => true,
        ConsoleConnect or RemoteConnect => false,
        _ => null,
    };

    /// <summary>Asks Windows to send <c>WM_WTSSESSION_CHANGE</c> for this session to a window. False when it refused.</summary>
    public static bool Register(nint window) => OperatingSystem.IsWindows() && WTSRegisterSessionNotification(window, 0);

    public static void Unregister(nint window)
    {
        if (OperatingSystem.IsWindows()) WTSUnRegisterSessionNotification(window);
    }

    [LibraryImport("wtsapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSRegisterSessionNotification(nint window, int flags);

    [LibraryImport("wtsapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSUnRegisterSessionNotification(nint window);
}
