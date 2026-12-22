using System.Diagnostics;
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
