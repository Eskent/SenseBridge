using System.Globalization;
using Microsoft.Win32;

namespace SenseBridge.Diagnostics;

/// <summary>
/// "Report a problem": the bug form on GitHub, opened in the browser with the version and Windows already filled in
/// (issue forms take field values from the address). Nothing personal goes into the address; the diagnostics zip is
/// dragged into the form by the user. SenseBridge itself sends nothing.
/// </summary>
public static class ProblemReport
{
    public const string NewIssue = "https://github.com/Eskent/SenseBridge/issues/new";

    /// <summary>The form's address, with the fields of <c>.github/ISSUE_TEMPLATE/bug_report.yml</c> (ids version, windows).</summary>
    public static string Url(string appVersion, string windows) =>
        $"{NewIssue}?template=bug_report.yml&version={Uri.EscapeDataString(appVersion)}&windows={Uri.EscapeDataString(windows)}";

    /// <summary>"Windows 11 25H2 (26200)": the edition people know, its release and build, read from the registry.</summary>
    public static string WindowsVersion()
    {
        var build = Environment.OSVersion.Version.Build;
        // ProductName still says "Windows 10" on Windows 11; the build tells them apart.
        var name = build >= 22000 ? "Windows 11" : "Windows 10";
        string? release = null;
        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
                release = key?.GetValue("DisplayVersion") as string;
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
            {
                // The name and build are enough.
            }
        }
        return release is { Length: > 0 }
            ? string.Create(CultureInfo.InvariantCulture, $"{name} {release} ({build})")
            : string.Create(CultureInfo.InvariantCulture, $"{name} ({build})");
    }
}
