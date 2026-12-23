using System.Runtime.Versioning;
using Microsoft.Win32;

namespace SenseBridge.Settings;

/// <summary>Whether SenseBridge starts with Windows.</summary>
public enum AutostartState
{
    Off,
    On,

    /// <summary>Registered, but switched off in Task Manager → Startup apps: that choice is the user's and stays.</summary>
    DisabledInTaskManager,
}

/// <summary>Where the Windows start entries live, so tests never touch the real registry.</summary>
public interface IStartEntries
{
    string? RunValue(string name);

    void SetRunValue(string name, string? value);

    /// <summary>Task Manager's own record for the entry (<c>StartupApproved\Run</c>), or null when it has none.</summary>
    byte[]? ApprovedValue(string name);
}

/// <summary>
/// Starting with Windows (SPEC §9.4): the background process starts in the tray, no window. One value under
/// <c>HKCU\…\CurrentVersion\Run</c>, off by default. Task Manager can switch it off without removing it (first byte
/// of its <c>StartupApproved</c> record odd); SenseBridge then shows it off and leaves that choice alone.
/// </summary>
public sealed class Autostart(IStartEntries entries, string hostExe)
{
    public const string ValueName = "SenseBridge";

    /// <summary>The command Windows runs: the background process from this copy of SenseBridge.</summary>
    public string Command { get; } = "\"" + hostExe + "\"";

    public AutostartState State
    {
        get
        {
            // An entry for another folder (moved, or another copy) would not start this one: off, and turning it on
            // points it here.
            if (!string.Equals(entries.RunValue(ValueName), Command, StringComparison.OrdinalIgnoreCase)) return AutostartState.Off;
            // Task Manager writes 02 (or 06) for enabled and 03 (or 07) for disabled in the first byte.
            return entries.ApprovedValue(ValueName) is { Length: > 0 } approved && (approved[0] & 1) == 1
                ? AutostartState.DisabledInTaskManager
                : AutostartState.On;
        }
    }

    public void Set(bool on) => entries.SetRunValue(ValueName, on ? Command : null);
}

/// <summary>The current user's registry.</summary>
[SupportedOSPlatform("windows")]
public sealed class RegistryStartEntries : IStartEntries
{
    private const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Approved = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";

    public string? RunValue(string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(Run);
        return key?.GetValue(name) as string;
    }

    public void SetRunValue(string name, string? value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(Run);
        if (value is null) key.DeleteValue(name, throwOnMissingValue: false);
        else key.SetValue(name, value, RegistryValueKind.String);
    }

    public byte[]? ApprovedValue(string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(Approved);
        return key?.GetValue(name) as byte[];
    }
}
