using SenseBridge.App.Localization;
using SenseBridge.Protocol;
using SenseBridge.Triggers;

namespace SenseBridge.App;

/// <summary>A trigger effect parameter; <see cref="Id"/> is also its text key (Trigger.Param.*).</summary>
public sealed record TriggerParam(string Id, int Min, int Max, int Default)
{
    public string Name => Loc.T($"Trigger.Param.{Id}");
}

/// <summary>A trigger mode as shown in the Lab editor: its parameters and how to build the 11-byte block.</summary>
public sealed class TriggerMode(string id, TriggerParam[] @params, TriggerMode.BuildFn build) : LocalizedObject
{
    public delegate bool BuildFn(ref TriggerEffect e, int[] p);

    public string Id { get; } = id;
    public string Name => Loc.T($"Trigger.Mode.{Id}");
    public TriggerParam[] Params { get; } = @params;
    public BuildFn Build { get; } = build;

    public override string ToString() => Name;

    public static IReadOnlyList<TriggerMode> All { get; } =
    [
        new("off", [], (ref TriggerEffect e, int[] _) => { TriggerEffects.Off(ref e); return true; }),
        new("feedback",
            [new("start", 0, 9, 3), new("strength", 0, 8, 6)],
            (ref TriggerEffect e, int[] p) => TriggerEffects.Feedback(ref e, p[0], p[1])),
        new("weapon",
            [new("start", 2, 7, 2), new("end", 3, 8, 6), new("strength", 0, 8, 8)],
            (ref TriggerEffect e, int[] p) => TriggerEffects.Weapon(ref e, p[0], p[1], p[2])),
        new("vibration",
            [new("start", 0, 9, 0), new("amplitude", 0, 8, 6), new("frequencyHz", 0, 255, 30)],
            (ref TriggerEffect e, int[] p) => TriggerEffects.Vibration(ref e, p[0], p[1], p[2])),
        new("slope",
            [new("start", 0, 8, 0), new("end", 1, 9, 9), new("startStrength", 1, 8, 1), new("endStrength", 1, 8, 8)],
            (ref TriggerEffect e, int[] p) => TriggerEffects.SlopeFeedback(ref e, p[0], p[1], p[2], p[3])),
        new("bow",
            [new("start", 0, 8, 1), new("end", 1, 8, 5), new("strength", 0, 8, 6), new("snapForce", 0, 8, 8)],
            (ref TriggerEffect e, int[] p) => TriggerEffects.Bow(ref e, p[0], p[1], p[2], p[3])),
        new("galloping",
            [new("start", 0, 8, 0), new("end", 1, 9, 9), new("firstFoot", 0, 6, 2),
             new("secondFoot", 1, 7, 4), new("frequencyHz", 0, 255, 20)],
            (ref TriggerEffect e, int[] p) => TriggerEffects.Galloping(ref e, p[0], p[1], p[2], p[3], p[4])),
        new("machine",
            [new("start", 0, 8, 1), new("end", 1, 9, 9), new("amplitudeA", 0, 7, 2),
             new("amplitudeB", 0, 7, 7), new("frequencyHz", 0, 255, 5), new("period", 0, 255, 10)],
            (ref TriggerEffect e, int[] p) => TriggerEffects.Machine(ref e, p[0], p[1], p[2], p[3], p[4], p[5])),
        new("rigid",
            [new("position", 0, 255, 60), new("strength", 0, 255, 200)],
            (ref TriggerEffect e, int[] p) => { TriggerEffects.SimpleFeedback(ref e, (byte)p[0], (byte)p[1]); return true; }),
        new("pulse",
            [new("position", 0, 255, 60), new("amplitude", 0, 255, 200), new("frequency", 0, 255, 30)],
            (ref TriggerEffect e, int[] p) => { TriggerEffects.SimpleVibration(ref e, (byte)p[0], (byte)p[1], (byte)p[2]); return true; }),
    ];
}
