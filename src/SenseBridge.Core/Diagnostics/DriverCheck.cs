using System.Diagnostics;
using Microsoft.Win32;

namespace SenseBridge.Diagnostics;

public sealed record DriverStatus(string Product, string Service, bool Installed, string? Version, string? Note);

/// <summary>
/// Read-only check of the third-party drivers SenseBridge can use (SPEC §3.4). Service names come from the
/// drivers' own INF files (refs/HidHide, refs/usbip-win2, refs/ViGEmBus). Nothing is installed or changed here.
/// </summary>
public static class DriverCheck
{
    private static readonly (string Product, string Service, string? Note)[] Known =
    [
        ("HidHide", "HidHide", "hides the real controller from games"),
        ("usbip-win2 (virtual device)", "usbip2_ude", "virtual controllers over USB/IP"),
        ("usbip-win2 (filter)", "usbip2_filter", null),
        ("ViGEmBus", "ViGEmBus", "fallback for Xbox 360 / DS4 emulation (project retired)"),
    ];

    public static IReadOnlyList<DriverStatus> Run()
    {
        var result = new List<DriverStatus>();
        foreach (var (product, service, note) in Known)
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
            result.Add(new DriverStatus(product, service, true, FileVersion(image), note));
        }
        return result;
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
