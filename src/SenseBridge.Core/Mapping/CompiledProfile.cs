using SenseBridge.Profiles;
using SenseBridge.Protocol;
using SenseBridge.Virtual;

namespace SenseBridge.Mapping;

/// <summary>One changed control, resolved for the read thread.</summary>
internal sealed class Binding
{
    public Buttons Source;
    public MapAction Action;
    public Activation Activation;
    public Buttons Target;
    public KeyStroke[] Keys = [];
    public MouseAction Mouse;
    public string? Profile;
    public MacroProgram? Macro;
}

/// <summary>One step of a compiled macro.</summary>
internal readonly record struct MacroOp(MacroStepKind Kind, KeyStroke Key, MouseAction Mouse, Buttons Pad, int Ms);

/// <summary>A macro resolved for the read thread: at most <see cref="MaxOps"/> valid steps.</summary>
internal sealed class MacroProgram(MacroOp[] ops, bool repeat)
{
    public const int MaxOps = Macro.MaxSteps;

    public MacroOp[] Ops { get; } = ops;
    public bool Repeat { get; } = repeat;
}

/// <summary>Gyro settings with values clamped to safe ranges.</summary>
internal readonly struct GyroConfig
{
    public readonly GyroOutput Output;
    public readonly GyroActivation Activation;
    public readonly Buttons Button;
    public readonly float Sensitivity, Acceleration, DeadZone;
    public readonly bool InvertX, InvertY;

    public GyroConfig(GyroMapping m)
    {
        Output = Enum.IsDefined(m.Output) ? m.Output : GyroOutput.Off;
        Activation = Enum.IsDefined(m.Activation) ? m.Activation : GyroActivation.Always;
        Button = Enum.TryParse<Buttons>(m.Button, out var b) && CompiledProfile.Controls.Contains(b) ? b : Buttons.L2;
        Sensitivity = double.IsFinite(m.Sensitivity) ? (float)Math.Clamp(m.Sensitivity, 1, 60) : 12;
        Acceleration = double.IsFinite(m.Acceleration) ? (float)Math.Clamp(m.Acceleration, 0, 2) : 0;
        DeadZone = double.IsFinite(m.DeadZone) ? (float)Math.Clamp(m.DeadZone, 0, 10) : 0.5f;
        InvertX = m.InvertX;
        InvertY = m.InvertY;
    }
}

internal readonly struct TouchConfig
{
    public readonly TouchpadMode Mode;
    public readonly TouchZoneLayout Layout;
    public readonly float Sensitivity;

    public TouchConfig(TouchpadMapping m)
    {
        Mode = Enum.IsDefined(m.Mode) ? m.Mode : TouchpadMode.Default;
        Layout = Enum.IsDefined(m.Layout) ? m.Layout : TouchZoneLayout.Halves;
        Sensitivity = double.IsFinite(m.Sensitivity) ? (float)Math.Clamp(m.Sensitivity, 0.1, 3) : 0.6f;
    }
}

/// <summary>A stick's settings with values clamped to safe ranges.</summary>
internal readonly struct StickConfig
{
    public readonly StickOutput Output;
    public readonly float Inner, Outer, Curve, MouseSpeed;
    public readonly bool Radial, InvertX, InvertY;

    public StickConfig(StickMapping m)
    {
        Output = Enum.IsDefined(m.Output) ? m.Output : StickOutput.Default;
        Inner = Fraction(m.DeadZone, 0.9);
        Outer = Math.Max(Inner + 0.05f, 1 - Fraction(m.OuterDeadZone, 0.5));
        Curve = double.IsFinite(m.Curve) ? (float)Math.Clamp(m.Curve, 0.3, 3) : 1;
        MouseSpeed = double.IsFinite(m.MouseSpeed) ? (float)Math.Clamp(m.MouseSpeed, 100, 5000) : 1200;
        Radial = m.Shape != DeadZoneShape.Axial;
        InvertX = m.InvertX;
        InvertY = m.InvertY;
    }

    /// <summary>No processing at all: raw bytes go through, bit for bit.</summary>
    public bool IsIdentity => Output == StickOutput.Default && Inner == 0 && Outer >= 1 && Curve == 1 && !InvertX && !InvertY;

    /// <summary>The same shape, curve and inversion without a target: what the Mapping page draws.</summary>
    public bool ShapesInput => Inner > 0 || Outer < 1 || Curve != 1 || InvertX || InvertY;

    internal static float Fraction(double v, double max) => double.IsFinite(v) ? (float)Math.Clamp(v, 0, max) : 0;
}

internal readonly struct TriggerConfig
{
    /// <summary>Raw travel (0–255) past which a pull reads as pressed for button actions: the dead zone, at least 5 %.</summary>
    public readonly byte PressPoint;
    public readonly float Inner, Outer;

    public TriggerConfig(TriggerMapping m)
    {
        Inner = StickConfig.Fraction(m.DeadZone, 0.9);
        Outer = Math.Max(Inner + 0.05f, 1 - StickConfig.Fraction(m.OuterDeadZone, 0.5));
        PressPoint = (byte)Math.Round(Math.Max(Inner, 0.05f) * 255);
    }

    public bool IsIdentity => Inner == 0 && Outer >= 1;

    public byte Apply(byte raw)
    {
        if (IsIdentity) return raw;
        var v = raw / 255f;
        if (v <= Inner) return 0;
        return (byte)Math.Round(Math.Clamp((v - Inner) / (Outer - Inner), 0, 1) * 255);
    }
}

/// <summary>
/// A profile turned into tables the mapping engine reads on a controller's read thread (SPEC §10.7). Built once per
/// profile change; immutable, so the read thread picks up a new one by reading a single reference. Unknown names in a
/// hand-edited file are skipped, never fatal.
/// </summary>
public sealed class CompiledProfile
{
    /// <summary>Gamepad controls a binding can use as its source or target, in the order the Mapping page lists them.</summary>
    public static IReadOnlyList<Buttons> Controls { get; } =
    [
        Buttons.Cross, Buttons.Circle, Buttons.Square, Buttons.Triangle,
        Buttons.DpadUp, Buttons.DpadDown, Buttons.DpadLeft, Buttons.DpadRight,
        Buttons.L1, Buttons.R1, Buttons.L2, Buttons.R2, Buttons.L3, Buttons.R3,
        Buttons.Create, Buttons.Options, Buttons.PS, Buttons.Touchpad, Buttons.Mute,
        Buttons.FnLeft, Buttons.FnRight, Buttons.PaddleLeft, Buttons.PaddleRight,
    ];

    /// <summary>Touchpad zones are sources too, on bits no real control uses.</summary>
    internal static readonly (string Name, Buttons Bit)[] ZoneSources =
    [
        ("Left", (Buttons)(1u << 24)), ("Right", (Buttons)(1u << 25)),
        ("TopLeft", (Buttons)(1u << 26)), ("TopRight", (Buttons)(1u << 27)),
        ("BottomLeft", (Buttons)(1u << 28)), ("BottomRight", (Buttons)(1u << 29)),
    ];

    /// <summary>Every bit a real control can set.</summary>
    internal const Buttons RealButtons = (Buttons)((1u << 23) - 1);

    private CompiledProfile(string id, Profile profile)
    {
        Id = id;
        Emulation = Enum.IsDefined(profile.Emulation) ? profile.Emulation : EmulationMode.Off;
        Left = new StickConfig(profile.LeftStick);
        Right = new StickConfig(profile.RightStick);
        L2 = new TriggerConfig(profile.LeftTrigger);
        R2 = new TriggerConfig(profile.RightTrigger);
        Gyro = new GyroConfig(profile.Gyro);
        Touch = new TouchConfig(profile.Touchpad);

        var macros = new Dictionary<string, MacroProgram>(StringComparer.Ordinal);
        foreach (var macro in profile.Macros)
            if (macro is { Id.Length: > 0 } && CompileMacro(macro) is { } program) macros.TryAdd(macro.Id, program);

        var bindings = new List<Binding>();
        foreach (var source in Controls)
        {
            if (!profile.Buttons.TryGetValue(source.ToString(), out var m) || m is null) continue;
            if (Resolve(source, m, macros) is { } binding) bindings.Add(binding);
        }
        if (Touch.Mode == TouchpadMode.Zones)
        {
            foreach (var (name, bit) in ZoneSources)
            {
                if (!TouchZones.InLayout(name, Touch.Layout) || !profile.Touchpad.Zones.TryGetValue(name, out var m) || m is null) continue;
                if (Resolve(bit, m, macros) is not { } binding) continue;
                bindings.Add(binding);
                ZoneMask |= bit;
            }
        }
        Bindings = [.. bindings];

        var changed = Buttons.None;
        foreach (var b in Bindings) changed |= b.Source;
        Passthrough = ~changed & RealButtons;
        TouchpadBound = (changed & Buttons.Touchpad) != 0;
        UsesKeyboardOrMouse = Bindings.Any(b => b.Action is MapAction.Keys or MapAction.Mouse or MapAction.Macro) ||
                              Left.Output == StickOutput.Mouse || Right.Output == StickOutput.Mouse ||
                              Gyro.Output == GyroOutput.Mouse || Touch.Mode == TouchpadMode.Mouse;
        IsIdentity = Bindings.Length == 0 && Left.IsIdentity && Right.IsIdentity && L2.IsIdentity && R2.IsIdentity &&
                     Gyro.Output == GyroOutput.Off && Touch.Mode == TouchpadMode.Default;
    }


    public string Id { get; }

    public EmulationMode Emulation { get; }

    /// <summary>Nothing changes: the host can pass input straight to the virtual controller.</summary>
    public bool IsIdentity { get; }

    /// <summary>The Mute button keeps its own job (the profile gives it no action): it can mute the microphone.</summary>
    public bool MuteIsFree => (Passthrough & Buttons.Mute) != 0;

    public bool UsesKeyboardOrMouse { get; }

    internal Binding[] Bindings { get; }
    internal Buttons Passthrough { get; }
    internal StickConfig Left { get; }
    internal StickConfig Right { get; }
    internal TriggerConfig L2 { get; }
    internal TriggerConfig R2 { get; }
    internal GyroConfig Gyro { get; }
    internal TouchConfig Touch { get; }

    /// <summary>Zones that have an action; a click elsewhere stays a touchpad click.</summary>
    internal Buttons ZoneMask { get; }

    /// <summary>The touchpad click has its own action (in mouse mode it is then not a left click).</summary>
    internal bool TouchpadBound { get; }

    /// <summary>The profile that changes nothing.</summary>
    public static CompiledProfile Identity { get; } = new(Profile.DefaultId, new Profile());

    public static CompiledProfile Compile(string id, Profile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return new CompiledProfile(id, profile);
    }

    private static MacroProgram? CompileMacro(Macro macro)
    {
        var ops = new List<MacroOp>();
        foreach (var step in macro.Steps)
        {
            if (ops.Count == MacroProgram.MaxOps) break;
            if (step is null) continue;
            switch (step.Kind)
            {
                case MacroStepKind.KeyDown or MacroStepKind.KeyUp when step.Key is not null && KeyCatalog.TryGet(step.Key, out var key):
                    ops.Add(new MacroOp(step.Kind, KeyStroke.From(key), default, default, 0));
                    break;
                case MacroStepKind.MouseDown or MacroStepKind.MouseUp when step.Mouse is { } button && Enum.IsDefined(button) &&
                                                                         button is not (MouseAction.WheelUp or MouseAction.WheelDown):
                    ops.Add(new MacroOp(step.Kind, default, button, default, 0));
                    break;
                case MacroStepKind.Wheel when step.Mouse is MouseAction.WheelUp or MouseAction.WheelDown:
                    ops.Add(new MacroOp(step.Kind, default, step.Mouse.Value, default, 0));
                    break;
                case MacroStepKind.PadDown or MacroStepKind.PadUp when Enum.TryParse<Buttons>(step.Button, out var pad) && Controls.Contains(pad):
                    ops.Add(new MacroOp(step.Kind, default, default, pad, 0));
                    break;
                case MacroStepKind.Wait:
                    ops.Add(new MacroOp(step.Kind, default, default, default, Math.Clamp(step.Ms, 1, 10_000)));
                    break;
            }
        }
        return ops.Count == 0 ? null : new MacroProgram([.. ops], macro.RepeatWhileHeld);
    }

    private static Binding? Resolve(Buttons source, ButtonMapping m, Dictionary<string, MacroProgram> macros)
    {
        var b = new Binding
        {
            Source = source,
            Action = m.Action,
            Activation = Enum.IsDefined(m.Activation) ? m.Activation : Activation.Hold,
        };
        switch (m.Action)
        {
            case MapAction.Default:
                return null;
            case MapAction.Disabled:
                return b;
            case MapAction.Gamepad:
                if (!Enum.TryParse<Buttons>(m.Button, out var target) || !Controls.Contains(target)) return null;
                b.Target = target;
                return b;
            case MapAction.Keys:
                var keys = new List<KeyStroke>();
                foreach (var name in m.Keys ?? [])
                {
                    if (keys.Count == 4) break;
                    if (name is not null && KeyCatalog.TryGet(name, out var key)) keys.Add(KeyStroke.From(key));
                }
                if (keys.Count == 0) return null;
                b.Keys = [.. keys];
                return b;
            case MapAction.Mouse:
                if (m.Mouse is not { } mouse || !Enum.IsDefined(mouse)) return null;
                b.Mouse = mouse;
                return b;
            case MapAction.Profile:
                if (!ProfileStore.IsValidId(m.Profile)) return null;
                b.Profile = m.Profile;
                return b;
            case MapAction.Macro:
                if (m.Macro is null || !macros.TryGetValue(m.Macro, out var program)) return null;
                b.Macro = program;
                return b;
            default:
                return null;
        }
    }
}
