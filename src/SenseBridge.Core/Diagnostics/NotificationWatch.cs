using System.Runtime.InteropServices;
using SenseBridge.Protocol;

namespace SenseBridge.Diagnostics;

/// <summary>
/// When a notification is due (SPEC stage 2): each is told once and only again after the situation went away, so a
/// battery at 14 % or a program left running never nags.
/// </summary>
public sealed partial class NotificationWatch
{
    public const int LowBattery = 15, BatteryRearm = 20;

    private readonly HashSet<int> _toldBattery = [];
    private readonly HashSet<string> _toldPrograms = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>True once when a controller on battery drops to <see cref="LowBattery"/> %; again after charging.</summary>
    public bool BatteryLow(int controllerId, in ControllerState state)
    {
        if (state.Charging != ChargingState.Discharging || state.BatteryPercent >= BatteryRearm)
        {
            _toldBattery.Remove(controllerId);
            return false;
        }
        return state.BatteryPercent <= LowBattery && _toldBattery.Add(controllerId);
    }

    /// <summary>The programs just started (not told yet); ones that closed may be told again later.</summary>
    public IReadOnlyList<string> NewPrograms(IEnumerable<string> running)
    {
        var now = running.ToHashSet(StringComparer.OrdinalIgnoreCase);
        _toldPrograms.RemoveWhere(p => !now.Contains(p));
        return [.. now.Where(_toldPrograms.Add)];
    }

    /// <summary>
    /// The user is busy: a full-screen game or presentation, or quiet hours (Windows' own reading,
    /// <c>SHQueryUserNotificationState</c>). Notifications wait for another time.
    /// </summary>
    public static bool UserBusy()
    {
        if (!OperatingSystem.IsWindows()) return false;
        // QUNS_ACCEPTS_NOTIFICATIONS = 5; anything else (busy, full-screen D3D, presentation, quiet time, app) is quiet.
        return SHQueryUserNotificationState(out var state) == 0 && state != 5;
    }

    [LibraryImport("shell32.dll")]
    private static partial int SHQueryUserNotificationState(out int state);
}
