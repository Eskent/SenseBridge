using System.Diagnostics;
using System.Globalization;
using System.Text;
using SenseBridge.Logging;
using SenseBridge.Settings;
using Serilog;

namespace SenseBridge.Recovery;

/// <summary>
/// Crash handling (SPEC §6, failures): writes a masked crash report for unhandled exceptions, and detects an
/// unclean exit through a "running" marker file, so the next start can roll back system changes and offer
/// a diagnostics zip.
/// </summary>
public static class CrashGuard
{
    public static string CrashDirectory { get; } = Path.Combine(AppLog.DataDirectory, "crashes");

    private static string MarkerPath(string appName) => Path.Combine(AppLog.DataDirectory, $"{appName}.running");

    /// <summary>
    /// Call first thing at startup. Returns true if the previous run of <paramref name="appName"/> did not exit
    /// cleanly (crash, kill, power loss). Then writes the marker for this run. Never throws: a marker that cannot be
    /// read or written only means an unclean exit may go unnoticed.
    /// </summary>
    public static bool BeginRun(string appName)
    {
        var unclean = false;
        try
        {
            Directory.CreateDirectory(AppLog.DataDirectory);
            var marker = MarkerPath(appName);
            if (File.Exists(marker))
            {
                var text = AtomicFile.ReadAllText(marker).Trim();
                unclean = !int.TryParse(text, CultureInfo.InvariantCulture, out var pid) || !IsAlive(pid);
            }
            AtomicFile.WriteAllText(marker, Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Run marker of {App} is unavailable; an unclean exit may go unnoticed", appName);
        }
        if (unclean) Log.Warning("Previous {App} run did not exit cleanly", appName);
        return unclean;
    }

    /// <summary>Call on clean shutdown.</summary>
    public static void EndRun(string appName)
    {
        try
        {
            File.Delete(MarkerPath(appName));
        }
        catch (IOException ex)
        {
            Log.Warning(ex, "Could not remove run marker");
        }
    }

    /// <summary>
    /// Raised for an exception that ends the process, after its report and before the log closes: the last chance to undo
    /// system changes (the host reverts its journal here).
    /// </summary>
    public static event Action? Fatal;

    /// <summary>Hooks AppDomain and TaskScheduler handlers. UI frameworks add their own dispatcher hook.</summary>
    public static void InstallGlobalHandlers()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            WriteCrashReport(e.ExceptionObject as Exception, "AppDomain.UnhandledException");
            try
            {
                Fatal?.Invoke();
            }
            catch (Exception inner)
            {
                Log.Error(inner, "Undoing changes after a crash failed");
            }
            Log.CloseAndFlush();
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            WriteCrashReport(e.Exception, "TaskScheduler.UnobservedTaskException");
            e.SetObserved();
        };
    }

    /// <summary>
    /// Writes crashes\crash-*.txt (masked) and logs it. Never throws. The log stays open: most callers handled the error
    /// and the process goes on.
    /// </summary>
    public static string? WriteCrashReport(Exception? ex, string source)
    {
        try
        {
            Directory.CreateDirectory(CrashDirectory);
            var path = Path.Combine(CrashDirectory, $"crash-{DateTime.Now:yyyyMMdd-HHmmss-fff}.txt");
            var sb = new StringBuilder();
            var c = CultureInfo.InvariantCulture;
            sb.AppendLine(c, $"SenseBridge crash report {DateTime.Now.ToString("O", c)}");
            sb.AppendLine(c, $"Source: {source}");
            sb.AppendLine(c, $"App: {AppInfo.Version}  Windows: {Environment.OSVersion.Version}  .NET: {Environment.Version}");
            sb.AppendLine(c, $"Process: {Environment.ProcessPath}  64-bit: {Environment.Is64BitProcess}");
            sb.AppendLine();
            sb.AppendLine(ex?.ToString() ?? "(no exception object)");
            File.WriteAllText(path, AppLog.Masker.Mask(sb.ToString()));
            Log.Fatal(ex, "Crash ({Source}), report {Path}", source, path);
            return path;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsAlive(int pid)
    {
        if (pid == Environment.ProcessId) return false;
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited && p.ProcessName.StartsWith("SenseBridge", StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
