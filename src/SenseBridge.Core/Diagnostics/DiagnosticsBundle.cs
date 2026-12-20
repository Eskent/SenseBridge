using System.Globalization;
using System.IO.Compression;
using System.Text;
using SenseBridge.Devices;
using SenseBridge.Hid;
using SenseBridge.Logging;
using SenseBridge.Recovery;
using Serilog;

namespace SenseBridge.Diagnostics;

/// <summary>What the caller adds to a diagnostics zip besides what Core collects itself.</summary>
public sealed record DiagnosticsInput(
    IReadOnlyList<ControllerSession> Sessions,
    string? SettingsFile = null,
    string? ExtraPerformanceText = null,
    string? AppName = null);

/// <summary>
/// Builds the one-file diagnostics zip (SPEC §11): logs, crash reports, settings, last session log, versions of
/// Windows / .NET / hidapi / drivers, the Bluetooth check and a performance snapshot. Every text file passes through
/// an always-on <see cref="PrivacyMasker"/>. The zip is only saved; nothing is sent anywhere.
/// </summary>
public static class DiagnosticsBundle
{
    private const long MaxLogBytesPerFile = 5 * 1024 * 1024;

    public static string DefaultFileName() =>
        $"SenseBridge-diagnostics-{DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}.zip";

    public static void Create(string zipPath, DiagnosticsInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        // Diagnostics are masked even when the user turned privacy mode off in the UI.
        var masker = new PrivacyMasker(Environment.UserName, Environment.MachineName);
        foreach (var s in input.Sessions) masker.RegisterSecret(s.Info.MacAddress?.Replace(":", "", StringComparison.Ordinal));

        var temp = zipPath + ".tmp";
        using (var zip = ZipFile.Open(temp, ZipArchiveMode.Create))
        {
            AddText(zip, "README.txt", Readme(), masker);
            AddText(zip, "system.txt", SystemText(input), masker);
            AddText(zip, "drivers.txt", DriversText(), masker);
            AddText(zip, "bluetooth.txt", Safe(() => BluetoothCheck.Run().ToText()), masker);
            AddText(zip, "controllers.txt", ControllersText(input.Sessions), masker);
            AddText(zip, "performance.txt", PerformanceText(input), masker);

            if (input.SettingsFile is not null && File.Exists(input.SettingsFile))
                AddFile(zip, "settings/settings.json", input.SettingsFile, masker);
            foreach (var f in Files(AppLog.LogDirectory, "*.log")) AddFile(zip, $"logs/{Path.GetFileName(f)}", f, masker);
            foreach (var f in Files(CrashGuard.CrashDirectory, "crash-*.txt").TakeLast(10))
                AddFile(zip, $"crashes/{Path.GetFileName(f)}", f, masker);
            var lastSession = Files(Path.Combine(AppLog.DataDirectory, "sessions"), "*.txt").LastOrDefault();
            if (lastSession is not null) AddFile(zip, $"sessions/{Path.GetFileName(lastSession)}", lastSession, masker);
            var journal = Path.Combine(AppLog.DataDirectory, "journal.json");
            if (File.Exists(journal)) AddFile(zip, "journal.json", journal, masker);
        }
        File.Move(temp, zipPath, overwrite: true);
        Log.Information("Diagnostics zip saved: {Path}", zipPath);
    }

    private static string Readme() => """
        SenseBridge diagnostics
        =======================
        This zip was created on your PC by SenseBridge and has not been sent anywhere.
        Personal data is masked: MAC addresses keep only their last two bytes, your Windows user name,
        computer name and C:\Users\<name> paths are replaced, controller serial numbers are removed.

        Contents: system.txt, drivers.txt, bluetooth.txt, controllers.txt, performance.txt,
        settings/, logs/, crashes/ (last 10), sessions/ (latest recorded session), journal.json (pending system changes).
        """;

    private static string SystemText(DiagnosticsInput input)
    {
        var c = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.AppendLine(c, $"Created: {DateTime.Now.ToString("O", c)}");
        sb.AppendLine(c, $"App: {input.AppName ?? "SenseBridge"} {AppInfo.Version}");
        sb.AppendLine(c, $"Windows: {Environment.OSVersion.VersionString} (64-bit OS: {Environment.Is64BitOperatingSystem})");
        sb.AppendLine(c, $".NET: {Environment.Version}  Process 64-bit: {Environment.Is64BitProcess}");
        sb.AppendLine(c, $"CPU threads: {Environment.ProcessorCount}");
        sb.AppendLine(c, $"UI culture: {CultureInfo.CurrentUICulture.Name}  culture: {CultureInfo.CurrentCulture.Name}");
        sb.AppendLine(c, $"hidapi: {Safe(() => HidApi.Version)}");
        sb.AppendLine(c, $"Uptime: {TimeSpan.FromMilliseconds(Environment.TickCount64):d\\.hh\\:mm}");
        sb.AppendLine(c, $"Executable: {Environment.ProcessPath}");
        return sb.ToString();
    }

    private static string DriversText()
    {
        var sb = new StringBuilder();
        foreach (var d in Safe(DriverCheck.Run, []))
        {
            sb.AppendLine(CultureInfo.InvariantCulture,
                $"{d.Product}: {(d.Installed ? $"installed, version {d.Version ?? "?"}" : "not installed")} (service {d.Service}){(d.Note is null ? "" : $" — {d.Note}")}");
        }
        return sb.ToString();
    }

    private static string ControllersText(IReadOnlyList<ControllerSession> sessions)
    {
        if (sessions.Count == 0) return "No controllers connected.\n";
        var c = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        foreach (var s in sessions)
        {
            var st = s.GetState();
            var rate = s.InputRate.Snapshot();
            var lat = s.ProcessingLatency.Snapshot();
            sb.AppendLine(c, $"{s.Kind} over {s.Transport}{(s.IsSimulated ? " (simulated)" : "")}");
            sb.AppendLine(c, $"  MAC {s.Info.MacAddress ?? "?"}  firmware {s.Info.FirmwareVersion ?? "?"}  hardware {s.Info.HardwareVersion ?? "?"}  calibration {(s.Info.CalibrationOk ? "ok" : "missing")}");
            sb.AppendLine(c, $"  battery {st.BatteryPercent}% {st.Charging}  simple BT mode {st.SimpleMode}");
            sb.AppendLine(c, $"  input {rate.Hz:0} Hz, interval {rate.MinIntervalMs:0.0}-{rate.MaxIntervalMs:0.0} ms, total {rate.Total}, lost {rate.Lost}");
            sb.AppendLine(c, $"  report->state p50 {lat.P50Ms * 1000:0.0} us, p99 {lat.P99Ms * 1000:0.0} us, max {lat.MaxMs * 1000:0.0} us");
            sb.AppendLine(c, $"  output reports {s.OutputRate.Snapshot().Total}, reader allocations {s.ReaderAllocatedBytes} bytes");
        }
        return sb.ToString();
    }

    private static string PerformanceText(DiagnosticsInput input)
    {
        var sb = new StringBuilder();
        sb.AppendLine(ProcessMetrics.Format(new ProcessMetrics().Sample()));
        if (input.ExtraPerformanceText is not null) sb.AppendLine(input.ExtraPerformanceText);
        return sb.ToString();
    }

    private static IEnumerable<string> Files(string dir, string pattern) =>
        Directory.Exists(dir) ? Directory.GetFiles(dir, pattern).Order(StringComparer.Ordinal) : [];

    private static void AddFile(ZipArchive zip, string entryName, string path, PrivacyMasker masker)
    {
        try
        {
            // Log files are open for writing by Serilog; share both read and write.
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length > MaxLogBytesPerFile) fs.Seek(-MaxLogBytesPerFile, SeekOrigin.End);
            using var reader = new StreamReader(fs);
            AddText(zip, entryName, reader.ReadToEnd(), masker);
        }
        catch (IOException ex)
        {
            AddText(zip, entryName + ".error.txt", $"Could not read file: {ex.Message}", masker);
        }
    }

    private static void AddText(ZipArchive zip, string entryName, string text, PrivacyMasker masker)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        using var w = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        w.Write(masker.Mask(text));
    }

    private static string Safe(Func<string> f)
    {
        try
        {
            return f();
        }
        catch (Exception ex)
        {
            return $"(failed: {ex.Message})";
        }
    }

    private static T Safe<T>(Func<T> f, T fallback)
    {
        try
        {
            return f();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Diagnostics step failed");
            return fallback;
        }
    }
}
