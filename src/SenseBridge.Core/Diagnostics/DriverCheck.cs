using System.Diagnostics;
using Microsoft.Win32;

namespace SenseBridge.Diagnostics;

public sealed record DriverStatus(string Product, string Service, bool Installed, string? Version, string? Note);

/// <summary>
/// Read-only check of the third-party drivers SenseBridge can use (SPEC §3.4). Service names come from the
/// drivers' own INF files (refs/HidHide, refs/usbip-win2, refs/ViGEmBus). Nothing is installed or changed here.
/// The version is the installed package's (what its release page lists): the driver file's own version can lag
/// behind it (HidHide 1.5.230 ships HidHide.sys 1.4.181) or be missing (usbip2_ude.sys has none).
/// </summary>
public static class DriverCheck
{
    private static readonly (string Product, string Service, string Package, string? Note)[] Known =
    [
        ("HidHide", "HidHide", "HidHide", "hides the real controller from games"),
        ("usbip-win2 (virtual device)", "usbip2_ude", "USBip", "virtual controllers over USB/IP"),
        ("usbip-win2 (filter)", "usbip2_filter", "USBip", null),
        ("ViGEmBus", "ViGEmBus", "ViGEm Bus Driver", "fallback for Xbox 360 / DS4 emulation (project retired)"),
    ];

    private static readonly string[] UninstallKeys =
    [
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
        @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall",
    ];

    public static IReadOnlyList<DriverStatus> Run()
    {
        var result = new List<DriverStatus>();
        foreach (var (product, service, package, note) in Known)
        {
            if (!OperatingSystem.IsWindows())
            {
                result.Add(new DriverStatus(product, service, false, null, "not Windows"));
                continue;
            }
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{service}");
            // An uninstalled driver can leave its service key behind with only a Parameters subkey: a real
            // installation has the driver image.
            var image = key?.GetValue("ImagePath") as string;
            if (string.IsNullOrWhiteSpace(image))
            {
                result.Add(new DriverStatus(product, service, false, null, note));
                continue;
            }
            result.Add(new DriverStatus(product, service, true, PackageVersion(package) ?? FileVersion(image), note));
        }
        return result;
    }

    /// <summary>DisplayVersion of the installed package whose name starts with <paramref name="name"/>.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static string? PackageVersion(string name)
    {
        foreach (var root in UninstallKeys)
        {
            using var uninstall = Registry.LocalMachine.OpenSubKey(root);
            if (uninstall is null) continue;
            foreach (var id in uninstall.GetSubKeyNames())
            {
                using var app = uninstall.OpenSubKey(id);
                if (app?.GetValue("DisplayName") is string display && display.StartsWith(name, StringComparison.OrdinalIgnoreCase) &&
                    app.GetValue("DisplayVersion") is string version && !string.IsNullOrWhiteSpace(version))
                    return version.Trim();
            }
        }
        return null;
    }

    private static string? FileVersion(string? imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath)) return null;
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var path = imagePath.Trim('"');
        if (path.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase)) path = Path.Combine(windows, path[12..]);
        else if (path.StartsWith(@"System32\", StringComparison.OrdinalIgnoreCase)) path = Path.Combine(windows, path);
        else if (path.StartsWith(@"\??\", StringComparison.Ordinal)) path = path[4..];
        try
        {
            return File.Exists(path) ? FileVersionInfo.GetVersionInfo(path).FileVersion : null;
        }
        catch (IOException)
        {
            return null;
        }
    }
}
