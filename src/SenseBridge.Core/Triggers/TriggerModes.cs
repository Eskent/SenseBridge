using SenseBridge.Protocol;

namespace SenseBridge.Triggers;

/// <summary>A trigger effect parameter: its id (also its text key in the window), range and default.</summary>
public sealed record TriggerParamDef(string Id, int Min, int Max, int Default);

/// <summary>What an effect does in one zone of the trigger's travel (0–9): resistance 0–1, and whether it vibrates there.</summary>
public readonly record struct TriggerZone(double Force, bool Vibrates);

/// <summary>An adaptive trigger mode: its parameters, how to build the 11-byte block (PROTOCOL.md §5), and how it feels.</summary>
public sealed class TriggerModeDef(string id, TriggerParamDef[] parameters, TriggerModeDef.BuildFn build, Func<int[], TriggerZone[]> zones)
{
    public delegate bool BuildFn(ref TriggerEffect e, int[] p);

    public string Id { get; } = id;
    public IReadOnlyList<TriggerParamDef> Params { get; } = parameters;
    public BuildFn Build { get; } = build;

    public int[] Defaults => [.. Params.Select(p => p.Default)];

    /// <summary>The effect along the travel, zone by zone (10 zones), for drawing. <paramref name="values"/> as for <see cref="Build"/>.</summary>
    public TriggerZone[] Zones(int[] values) => zones(values);
}

/// <summary>
/// The trigger modes the window offers and profiles store (by id, with their parameter values): the SDK's modes from
/// Nielk1's generator (<see cref="TriggerEffects"/>) and two older "simple" ones.
/// </summary>
public static class TriggerModes
{
    private const int ZoneCount = 10;

    public static IReadOnlyList<TriggerModeDef> All { get; } =
    [
        new("off", [], (ref TriggerEffect e, int[] _) => { TriggerEffects.Off(ref e); return true; }, _ => Flat(0, 0, 0, false)),
        new("feedback",
            [new("start", 0, 9, 3), new("strength", 0, 8, 6)],
            (ref TriggerEffect e, int[] p) => TriggerEffects.Feedback(ref e, p[0], p[1]),
            p => Flat(p[0], 9, p[1] / 8.0, false)),
        new("weapon",
            [new("start", 2, 7, 2), new("end", 3, 8, 6), new("strength", 0, 8, 8)],
            (ref TriggerEffect e, int[] p) => TriggerEffects.Weapon(ref e, p[0], p[1], p[2]),
            p => Flat(p[0], p[1], p[2] / 8.0, false)),
        new("vibration",
            [new("start", 0, 9, 0), new("amplitude", 0, 8, 6), new("frequencyHz", 0, 255, 30)],
            (ref TriggerEffect e, int[] p) => TriggerEffects.Vibration(ref e, p[0], p[1], p[2]),
            p => Flat(p[0], 9, p[1] / 8.0, true)),
        new("slope",
            [new("start", 0, 8, 0), new("end", 1, 9, 9), new("startStrength", 1, 8, 1), new("endStrength", 1, 8, 8)],
            (ref TriggerEffect e, int[] p) => TriggerEffects.SlopeFeedback(ref e, p[0], p[1], p[2], p[3]),
            Slope),
        new("bow",
            [new("start", 0, 8, 1), new("end", 1, 8, 5), new("strength", 0, 8, 6), new("snapForce", 0, 8, 8)],
            (ref TriggerEffect e, int[] p) => TriggerEffects.Bow(ref e, p[0], p[1], p[2], p[3]),
            Bow),
        new("galloping",
            [new("start", 0, 8, 0), new("end", 1, 9, 9), new("firstFoot", 0, 6, 2),
             new("secondFoot", 1, 7, 4), new("frequencyHz", 0, 255, 20)],
            (ref TriggerEffect e, int[] p) => TriggerEffects.Galloping(ref e, p[0], p[1], p[2], p[3], p[4]),
            p => Flat(p[0], p[1], 0.5, true)),
        new("machine",
            [new("start", 0, 8, 1), new("end", 1, 9, 9), new("amplitudeA", 0, 7, 2),
             new("amplitudeB", 0, 7, 7), new("frequencyHz", 0, 255, 5), new("period", 0, 255, 10)],
            (ref TriggerEffect e, int[] p) => TriggerEffects.Machine(ref e, p[0], p[1], p[2], p[3], p[4], p[5]),
            p => Flat(p[0], p[1], Math.Max(p[2], p[3]) / 7.0, true)),
        new("rigid",
            [new("position", 0, 255, 60), new("strength", 0, 255, 200)],
            (ref TriggerEffect e, int[] p) => { TriggerEffects.SimpleFeedback(ref e, (byte)p[0], (byte)p[1]); return true; },
            p => Flat(p[0] * 9 / 255, 9, p[1] / 255.0, false)),
        new("pulse",
            [new("position", 0, 255, 60), new("amplitude", 0, 255, 200), new("frequency", 0, 255, 30)],
            (ref TriggerEffect e, int[] p) => { TriggerEffects.SimpleVibration(ref e, (byte)p[0], (byte)p[1], (byte)p[2]); return true; },
            p => Flat(p[0] * 9 / 255, 9, p[1] / 255.0, true)),
    ];

    public static TriggerModeDef? Find(string? id) => All.FirstOrDefault(m => m.Id == id);

    /// <summary>
    /// Builds the effect a profile names. Missing values take the mode's defaults; false when the mode is unknown or a
    /// value is out of its range.
    /// </summary>
    public static bool TryBuild(string? mode, IReadOnlyList<int>? values, ref TriggerEffect effect)
    {
        if (Find(mode) is not { } def) return false;
        var p = def.Defaults;
        for (var i = 0; i < p.Length && values is not null && i < values.Count; i++) p[i] = values[i];
        for (var i = 0; i < p.Length; i++)
            if (p[i] < def.Params[i].Min || p[i] > def.Params[i].Max) return false;
        return def.Build(ref effect, p);
    }

    private static TriggerZone[] Flat(int from, int to, double force, bool vibrates)
    {
        var z = new TriggerZone[ZoneCount];
        for (var i = Math.Max(0, from); i <= Math.Min(ZoneCount - 1, to); i++) z[i] = new TriggerZone(Math.Clamp(force, 0, 1), vibrates);
        return z;
    }

    private static TriggerZone[] Slope(int[] p)
    {
        var z = new TriggerZone[ZoneCount];
        var (start, end, s1, s2) = (p[0], p[1], p[2], p[3]);
        for (var i = start; i < ZoneCount; i++)
        {
            var t = end > start ? Math.Clamp((double)(i - start) / (end - start), 0, 1) : 1;
            z[i] = new TriggerZone((s1 + (s2 - s1) * t) / 8.0, false);
        }
        return z;
    }

    private static TriggerZone[] Bow(int[] p)
    {
        var z = Flat(p[0], p[1], p[2] / 8.0, false);
        // At the end the string snaps back with its own force.
        if (p[1] < ZoneCount) z[p[1]] = new TriggerZone(p[3] / 8.0, false);
        return z;
    }
}
