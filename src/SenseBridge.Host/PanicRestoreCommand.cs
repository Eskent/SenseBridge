using SenseBridge.Ipc;
using SenseBridge.Logging;
using SenseBridge.Recovery;
using SenseBridge.Settings;
using Serilog;

namespace SenseBridge.Host;

/// <summary>
/// <c>SenseBridge.Host.exe --panic-restore</c>, behind the "Panic restore" shortcut in the zip: undoes every system
/// change SenseBridge recorded (hidden controllers, a muted microphone), also when the window cannot start. A running
/// SenseBridge is asked to do it, so it does not put the changes back; otherwise the journal is reverted here.
/// The result is shown in a message box (the host has no console).
/// </summary>
internal static class PanicRestoreCommand
{
    public static int Run()
    {
        AppLog.Initialize("panic");
        try
        {
            var settings = new SettingsStore(SettingsStore.DefaultDirectory);
            settings.Load();
            HostText.SetLanguage(settings.Current.Language);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // English then.
        }

        int reverted = 0, failed = 0;
        var outcome = AppPaths.IsHostRunning() ? HostRequests.PanicRestore(TimeSpan.FromSeconds(2), out reverted, out failed) : HostRequests.Outcome.NoAnswer;
        if (outcome == HostRequests.Outcome.Busy)
        {
            // The window holds the host's only connection: Panic restore is right there.
            Log.Information("Panic restore from the shortcut: the window is open");
            Log.CloseAndFlush();
            System.Windows.Forms.MessageBox.Show(HostText.T("Tray.PanicBusy"), "SenseBridge", System.Windows.Forms.MessageBoxButtons.OK,
                System.Windows.Forms.MessageBoxIcon.Information);
            return 5;
        }
        if (outcome == HostRequests.Outcome.Done)
        {
            Log.Information("Panic restore through the running host: {Reverted} undone, {Failed} left", reverted, failed);
        }
        else
        {
            // No host, or one that does not answer: what no living process owns is undone here.
            var journal = new SystemJournal(options: new JournalOptions { LegacyOwnerAlive = AppPaths.IsHostRunning });
            journal.RegisterHandler(new Virtual.HidHideService(new Virtual.HidHideDriver(), journal));
            journal.RegisterHandler(new Audio.MicrophoneMute(new Audio.WindowsMicrophones(), journal));
            (reverted, failed) = journal.RevertAll("panic-restore (shortcut)");
            Log.Information("Panic restore from the shortcut: {Reverted} undone, {Failed} left", reverted, failed);
        }
        Log.CloseAndFlush();

        System.Windows.Forms.MessageBox.Show(
            failed == 0 ? HostText.F("Tray.Restored", reverted) : HostText.F("Tray.RestoreFailed", failed), "SenseBridge",
            System.Windows.Forms.MessageBoxButtons.OK,
            failed == 0 ? System.Windows.Forms.MessageBoxIcon.Information : System.Windows.Forms.MessageBoxIcon.Warning);
        return failed == 0 ? 0 : 4;
    }
}
