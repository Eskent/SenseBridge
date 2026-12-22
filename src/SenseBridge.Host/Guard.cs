using System.Diagnostics;
using System.Globalization;
using SenseBridge.Logging;
using SenseBridge.Recovery;
using SenseBridge.Virtual;
using Serilog;

namespace SenseBridge.Host;

/// <summary>
/// A small second copy of the host (<c>--guard</c>) that lives only while the host has system changes to undo. If the
/// host dies without undoing them ("End task", a crash past every handler), the guard reverts the journal within
/// seconds. It is started through a short-lived launcher (<c>--guard-launch</c>), so it is not in the host's process
/// tree: "End process tree" on the host does not take it along.
/// </summary>
internal static class Guard
{
    public static string MutexName => $@"Local\SenseBridge.Guard.{AppPaths.InstanceName}";

    /// <summary>Runs the launcher or the guard. Never throws.</summary>
    public static int Run(string[] args)
    {
        try
        {
            if (args.Length < 3) return 2;
            if (args[0] == "--guard-launch")
            {
                // Start the guard and leave at once: its parent is then gone, so it is outside the host's tree.
                Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true, ArgumentList = { "--guard", args[1], args[2] } })?.Dispose();
                return 0;
            }
            return Watch(int.Parse(args[1], CultureInfo.InvariantCulture),
                new DateTime(long.Parse(args[2], CultureInfo.InvariantCulture), DateTimeKind.Utc));
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Guard failed");
            return 1;
        }
    }

    private static int Watch(int hostPid, DateTime hostStart)
    {
        using var mutex = new Mutex(initiallyOwned: true, MutexName, out var first);
        if (!first) return 0; // another guard watches already
        AppLog.Initialize("guard");
        using var journal = new SystemJournal();
        journal.RegisterHandler(new HidHideService(new HidHideDriver(), journal));
        journal.RegisterHandler(new SenseBridge.Audio.MicrophoneMute(new SenseBridge.Audio.WindowsMicrophones(), journal));

        using var host = Open(hostPid, hostStart);
        var nothingToGuard = 0;
        while (host is not null && !host.WaitForExit(2000))
        {
            // Nothing left to undo: leave. Seen twice in a row, so a change recorded meanwhile is not missed.
            if (journal.Entries.Any(e => e.OwnerPid == hostPid)) nothingToGuard = 0;
            else if (++nothingToGuard >= 2) return 0;
        }
        var (reverted, failed) = journal.RevertAll("the host ended without undoing its changes");
        if (reverted + failed > 0) Log.Warning("Guard: the host ended; {Reverted} change(s) undone, {Failed} left", reverted, failed);
        // Something refused (HidHide held by its settings app): keep trying until it is done, or until a new host runs
        // (it retries itself).
        while (journal.HasOrphans && !AppPaths.IsHostRunning())
        {
            Thread.Sleep(2000);
            if (journal.RevertAll("retry after the host ended").Reverted > 0) Log.Information("Guard: the rest is undone now");
        }
        Log.CloseAndFlush();
        return 0;
    }

    private static Process? Open(int pid, DateTime start)
    {
        if (!SystemJournal.ProcessIsAlive(pid, start)) return null;
        try
        {
            return Process.GetProcessById(pid);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Starts a guard for this host unless one runs. Demo hosts change nothing and need none.</summary>
    public static void Ensure()
    {
        if (Mutex.TryOpenExisting(MutexName, out var running))
        {
            running.Dispose();
            return;
        }
        var (pid, start) = SystemJournal.CurrentProcess;
        Process.Start(new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "--guard-launch", pid.ToString(CultureInfo.InvariantCulture), start.Ticks.ToString(CultureInfo.InvariantCulture) },
        })?.Dispose();
    }

    /// <summary>A guard from the previous run may still be undoing its changes: wait for it before touching anything.</summary>
    public static void WaitForPrevious(TimeSpan timeout)
    {
        if (!Mutex.TryOpenExisting(MutexName, out var guard)) return;
        using (guard)
        {
            try
            {
                if (guard.WaitOne(timeout)) guard.ReleaseMutex();
                else Log.Warning("The previous guard did not finish within {Seconds} s", timeout.TotalSeconds);
            }
            catch (AbandonedMutexException)
            {
                guard.ReleaseMutex();
            }
        }
    }
}

/// <summary>
/// An ordinary hidden top-level window on the tray thread: Windows sends <c>WM_QUERYENDSESSION</c> and
/// <c>WM_ENDSESSION</c> to such windows, not to message-only ones. It also hears when this Windows session leaves the
/// screen for another user's, and when it comes back.
/// </summary>
internal sealed class SessionWatcher : NativeWindow, IDisposable
{
    private const int WmQueryEndSession = 0x0011;
    private const int WmEndSession = 0x0016;
    private const nint EndSessionCloseApp = 0x1;
    private readonly SessionEnd _sessionEnd;
    private readonly Action _ended;
    private readonly Action<bool> _screen;
    private readonly bool _registered;

    /// <param name="sessionEnd">Reverts the journal.</param>
    /// <param name="ended">Runs after the revert (the run marker goes, so the next start is not taken for a crash).</param>
    /// <param name="screen">False when another Windows user took the screen, true when this session has it again.</param>
    public SessionWatcher(SessionEnd sessionEnd, Action ended, Action<bool> screen)
    {
        _sessionEnd = sessionEnd;
        _ended = ended;
        _screen = screen;
        CreateHandle(new CreateParams { Caption = "SenseBridge.Host session" });
        _registered = SessionNotifications.Register(Handle);
        if (!_registered) Log.Warning("Windows did not register session changes: switching users keeps the controller here");
    }

    protected override void WndProc(ref Message m)
    {
        switch (m.Msg)
        {
            case WmQueryEndSession:
                m.Result = SessionEnd.OnQuery() ? 1 : 0;
                return;
            case SessionNotifications.WmWtsSessionChange:
                try
                {
                    if (SessionNotifications.Left(m.WParam) is { } left) _screen(!left);
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Handling a Windows session change failed");
                }
                break;
            case WmEndSession:
                if ((m.LParam & EndSessionCloseApp) != 0 && m.WParam != 0)
                {
                    // Restart Manager closes this app (an installer), not the session: exit normally, which undoes everything.
                    Log.Information("Windows asks SenseBridge to close (Restart Manager)");
                    Application.ExitThread();
                    m.Result = 0;
                    return;
                }
                _sessionEnd.OnEnd(m.WParam != 0);
                if (_sessionEnd.Ended)
                {
                    _ended();
                    Log.CloseAndFlush();
                }
                m.Result = 0;
                return;
        }
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        if (_registered) SessionNotifications.Unregister(Handle);
        DestroyHandle();
    }
}
