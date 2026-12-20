using SenseBridge.Protocol;
using SenseBridge.Triggers;

namespace SenseBridge.App;

public sealed record TriggerParam(string Name, int Min, int Max, int Default);

/// <summary>A trigger mode as shown in the Lab editor: its parameters and how to build the 11-byte block.</summary>
public sealed record TriggerMode(string Name, TriggerParam[] Params, TriggerMode.BuildFn Build)
{
    public delegate bool BuildFn(ref TriggerEffect e, int[] p);

    public override string ToString() => Name;

    public static IReadOnlyList<TriggerMode> All { get; } =
    [
        new("Off", [], (ref TriggerEffect e, int[] _) => { TriggerEffects.Off(ref e); return true; }),
        new("Feedback",
            [new("Start position", 0, 9, 3), new("Strength", 0, 8, 6)],
            (ref TriggerEffect e, int[] p) => TriggerEffects.Feedback(ref e, p[0], p[1])),
        new("Weapon",
            [new("Start position", 2, 7, 2), new("End position", 3, 8, 6), new("Strength", 0, 8, 8)],
            (ref TriggerEffect e, int[] p) => TriggerEffects.Weapon(ref e, p[0], p[1], p[2])),
        new("Vibration",
            [new("Start position", 0, 9, 0), new("Amplitude", 0, 8, 6), new("Frequency, Hz", 0, 255, 30)],
            (ref TriggerEffect e, int[] p) => TriggerEffects.Vibration(ref e, p[0], p[1], p[2])),
        new("Slope feedback",
            [new("Start position", 0, 8, 0), new("End position", 1, 9, 9), new("Start strength", 1, 8, 1), new("End strength", 1, 8, 8)],
            (ref TriggerEffect e, int[] p) => TriggerEffects.SlopeFeedback(ref e, p[0], p[1], p[2], p[3])),
        new("Bow",
            [new("Start position", 0, 8, 1), new("End position", 1, 8, 5), new("Strength", 0, 8, 6), new("Snap force", 0, 8, 8)],
            (ref TriggerEffect e, int[] p) => TriggerEffects.Bow(ref e, p[0], p[1], p[2], p[3])),
        new("Galloping",
            [new("Start position", 0, 8, 0), new("End position", 1, 9, 9), new("First foot", 0, 6, 2),
             new("Second foot", 1, 7, 4), new("Frequency, Hz", 0, 255, 20)],
            (ref TriggerEffect e, int[] p) => TriggerEffects.Galloping(ref e, p[0], p[1], p[2], p[3], p[4])),
        new("Machine",
            [new("Start position", 0, 8, 1), new("End position", 1, 9, 9), new("Amplitude A", 0, 7, 2),
             new("Amplitude B", 0, 7, 7), new("Frequency, Hz", 0, 255, 5), new("Period", 0, 255, 10)],
            (ref TriggerEffect e, int[] p) => TriggerEffects.Machine(ref e, p[0], p[1], p[2], p[3], p[4], p[5])),
        new("Rigid (legacy)",
            [new("Position", 0, 255, 60), new("Strength", 0, 255, 200)],
            (ref TriggerEffect e, int[] p) => { TriggerEffects.SimpleFeedback(ref e, (byte)p[0], (byte)p[1]); return true; }),
        new("Pulse (legacy)",
            [new("Position", 0, 255, 60), new("Amplitude", 0, 255, 200), new("Frequency", 0, 255, 30)],
            (ref TriggerEffect e, int[] p) => { TriggerEffects.SimpleVibration(ref e, (byte)p[0], (byte)p[1], (byte)p[2]); return true; }),
    ];
}
