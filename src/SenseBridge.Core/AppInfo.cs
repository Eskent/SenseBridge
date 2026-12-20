using System.Reflection;

namespace SenseBridge;

/// <summary>The product version as released, e.g. <c>0.1.0-preview.1</c> (informational version without build metadata).</summary>
public static class AppInfo
{
    public static string Version { get; } = Read();

    private static string Read()
    {
        var assembly = typeof(AppInfo).Assembly;
        var v = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? assembly.GetName().Version?.ToString(3)
                ?? "0.0.0";
        var plus = v.IndexOf('+', StringComparison.Ordinal);
        return plus < 0 ? v : v[..plus];
    }
}
