namespace SenseBridge.Profiles;

/// <summary>What an imported profile would do on this PC, outside games.</summary>
public enum ProfileActionKind
{
    /// <summary>A control presses keys.</summary>
    Keys,

    /// <summary>A control clicks or scrolls.</summary>
    Mouse,

    /// <summary>A control plays a macro.</summary>
    Macro,

    /// <summary>A stick, the gyro or the touchpad moves the pointer.</summary>
    Cursor,

    /// <summary>The profile turns on by itself while this game is in front.</summary>
    Game,
}

/// <param name="Kind">What it does.</param>
/// <param name="Control">The control ("Cross", "LeftStick", "Gyro", "Touchpad.Left") or, for a game, the game.</param>
/// <param name="Detail">The keys ("Win + R"), the mouse button, the macro's name or nothing.</param>
/// <param name="Dangerous">It can open Windows menus or run what it types (Win, Alt + F4, a macro that types and presses Enter).</param>
public readonly record struct ProfileAction(ProfileActionKind Kind, string Control, string Detail, bool Dangerous);

/// <summary>
/// A profile from a file (import) is not trusted until the user confirms it: until then its keys, mouse, macros and
/// switching with games are off. Those are what a shared profile could turn against the PC: a macro has room for
/// Win + R and a one-line command.
/// </summary>
public static class ProfileSafety
{
    /// <summary>Import reads at most this much: a hand-made profile is a few kilobytes.</summary>
    public const long MaxImportBytes = 1024 * 1024;

    /// <summary>The profile as the background process runs it: an unconfirmed one without keys, mouse, macros and games.</summary>
    public static Profile Restrict(Profile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (!profile.Unconfirmed) return profile;
        var safe = profile.Copy();
        safe.Games = [];
        safe.Macros = [];
        safe.Buttons = Keep(safe.Buttons);
        safe.Touchpad.Zones = Keep(safe.Touchpad.Zones);
        if (safe.Touchpad.Mode == TouchpadMode.Mouse) safe.Touchpad.Mode = TouchpadMode.Default;
        if (safe.LeftStick.Output == StickOutput.Mouse) safe.LeftStick.Output = StickOutput.Default;
        if (safe.RightStick.Output == StickOutput.Mouse) safe.RightStick.Output = StickOutput.Default;
        if (safe.Gyro.Output == GyroOutput.Mouse) safe.Gyro.Output = GyroOutput.Off;
        return safe;

        static Dictionary<string, ButtonMapping> Keep(Dictionary<string, ButtonMapping> map) =>
            map.Where(kv => kv.Value.Action is not (MapAction.Keys or MapAction.Mouse or MapAction.Macro))
                .ToDictionary(kv => kv.Key, kv => kv.Value);
    }

    /// <summary>Everything <see cref="Restrict"/> turns off, for the user to look at before confirming.</summary>
    public static IReadOnlyList<ProfileAction> Actions(Profile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var list = new List<ProfileAction>();
        foreach (var (control, map) in profile.Buttons) Add(control, map);
        foreach (var (zone, map) in profile.Touchpad.Zones) Add("Touchpad." + zone, map);
        if (profile.LeftStick.Output == StickOutput.Mouse) list.Add(new(ProfileActionKind.Cursor, "LeftStick", "", false));
        if (profile.RightStick.Output == StickOutput.Mouse) list.Add(new(ProfileActionKind.Cursor, "RightStick", "", false));
        if (profile.Gyro.Output == GyroOutput.Mouse) list.Add(new(ProfileActionKind.Cursor, "Gyro", "", false));
        if (profile.Touchpad.Mode == TouchpadMode.Mouse) list.Add(new(ProfileActionKind.Cursor, "Touchpad", "", false));
        foreach (var game in profile.Games) list.Add(new(ProfileActionKind.Game, game, "", false));
        // Dangerous first, so they are seen even in a long list.
        return [.. list.OrderByDescending(a => a.Dangerous)];

        void Add(string control, ButtonMapping map)
        {
            switch (map.Action)
            {
                case MapAction.Keys:
                    var keys = (map.Keys ?? []).Where(k => !string.IsNullOrWhiteSpace(k)).ToList();
                    list.Add(new(ProfileActionKind.Keys, control, string.Join(" + ", keys.Select(Mapping.KeyCatalog.Caption)), DangerousKeys(keys)));
                    break;
                case MapAction.Mouse:
                    list.Add(new(ProfileActionKind.Mouse, control, map.Mouse?.ToString() ?? "", false));
                    break;
                case MapAction.Macro:
                    var macro = profile.Macros.FirstOrDefault(m => m.Id == map.Macro);
                    list.Add(new(ProfileActionKind.Macro, control, macro?.Name ?? map.Macro ?? "", macro is not null && DangerousMacro(macro)));
                    break;
            }
        }
    }

    /// <summary>The Windows key (menus, Run, settings), Alt + F4 (closes windows) or Ctrl + Shift + Esc (Task Manager).</summary>
    public static bool DangerousKeys(IReadOnlyCollection<string> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var names = keys.Select(Canonical).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return names.Contains("LeftWin") || names.Contains("RightWin")
               || (Has("Alt") && names.Contains("F4"))
               || (Has("Ctrl") && Has("Shift") && names.Contains("Escape"));

        bool Has(string modifier) => names.Contains("Left" + modifier) || names.Contains("Right" + modifier);
    }

    /// <summary>A macro that presses a dangerous combination, or types at least three keys and then Enter (a command).</summary>
    public static bool DangerousMacro(Macro macro)
    {
        ArgumentNullException.ThrowIfNull(macro);
        var held = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var typed = 0;
        foreach (var step in macro.Steps)
        {
            if (step.Key is not { } key) continue;
            var name = Canonical(key);
            if (step.Kind == MacroStepKind.KeyUp)
            {
                held.Remove(name);
                continue;
            }
            if (step.Kind != MacroStepKind.KeyDown) continue;
            held.Add(name);
            if (DangerousKeys(held)) return true;
            if (name.Equals("Enter", StringComparison.OrdinalIgnoreCase))
            {
                if (typed >= 3) return true;
            }
            else typed++;
        }
        return false;
    }

    /// <summary>The catalog's own name ("Win" → "LeftWin"), or the name as written.</summary>
    private static string Canonical(string? name) => name is null ? "" : Mapping.KeyCatalog.TryGet(name, out var key) ? key.Name : name;
}
