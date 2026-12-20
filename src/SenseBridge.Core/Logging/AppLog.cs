using System.Globalization;
using Serilog;
using Serilog.Events;
using Serilog.Formatting;
using Serilog.Formatting.Display;

namespace SenseBridge.Logging;

public static class AppLog
{
    private const long FileSizeLimit = 10 * 1024 * 1024; // SPEC §6: 10 MB × 5 files
    private const int RetainedFiles = 5;
    private const string Template = "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] {Message:lj}{NewLine}{Exception}";

    public static string DataDirectory => AppPaths.DataDirectory;

    public static string LogDirectory { get; } = Path.Combine(DataDirectory, "logs");

    /// <summary>Masker applied to every log line before it is written (privacy mode, on by default).</summary>
    public static PrivacyMasker Masker => PrivacyMasker.Default;

    /// <summary>Configures the global Serilog logger: size-based rolling file, personal data masked.</summary>
    public static void Initialize(string appName)
    {
        Directory.CreateDirectory(LogDirectory);
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .WriteTo.File(
                new MaskingFormatter(new MessageTemplateTextFormatter(Template, CultureInfo.InvariantCulture), Masker),
                Path.Combine(LogDirectory, $"{appName}.log"),
                fileSizeLimitBytes: FileSizeLimit,
                rollOnFileSizeLimit: true,
                retainedFileCountLimit: RetainedFiles,
                rollingInterval: RollingInterval.Infinite)
            .CreateLogger();
        Log.Information("{App} {Version} starting, Windows {Os}, .NET {Runtime}", appName,
            AppInfo.Version, Environment.OSVersion.Version, Environment.Version);
    }

    /// <summary>Formats with the inner formatter, then masks the whole line.</summary>
    private sealed class MaskingFormatter(ITextFormatter inner, PrivacyMasker masker) : ITextFormatter
    {
        public void Format(LogEvent logEvent, TextWriter output)
        {
            using var buffer = new StringWriter(CultureInfo.InvariantCulture);
            inner.Format(logEvent, buffer);
            output.Write(masker.Mask(buffer.ToString()));
        }
    }
}
