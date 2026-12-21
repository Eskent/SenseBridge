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

    private CompiledProfile(string id, Profile profile)
    {
        Id = id;
        Emulation = Enum.IsDefined(profile.Emulation) ? profile.Emulation : EmulationMode.Off;
        Left = new StickConfig(profile.LeftStick);
        Right = new StickConfig(profile.RightStick);
        L2 = new TriggerConfig(profile.LeftTrigger);
        R2 = new TriggerConfig(profile.RightTrigger);

        var bindings = new List<Binding>();
        foreach (var source in Controls)
        {
            if (!profile.Buttons.TryGetValue(source.ToString(), out var m) || m is null) continue;
            if (Resolve(source, m) is { } binding) bindings.Add(binding);
        }
        Bindings = [.. bindings];

        var changed = Buttons.None;
        foreach (var b in Bindings) changed |= b.Source;
        Passthrough = ~changed;
        UsesKeyboardOrMouse = Bindings.Any(b => b.Action is MapAction.Keys or MapAction.Mouse) ||
                              Left.Output == StickOutput.Mouse || Right.Output == StickOutput.Mouse;
        IsIdentity = Bindings.Length == 0 && Left.IsIdentity && Right.IsIdentity && L2.IsIdentity && R2.IsIdentity;
    }

    public string Id { get; }

    public EmulationMode Emulation { get; }

    /// <summary>Nothing changes: the host can pass input straight to the virtual controller.</summary>
    public bool IsIdentity { get; }

    public bool UsesKeyboardOrMouse { get; }

    internal Binding[] Bindings { get; }
    internal Buttons Passthrough { get; }
    internal StickConfig Left { get; }
    internal StickConfig Right { get; }
    internal TriggerConfig L2 { get; }
    internal TriggerConfig R2 { get; }

    /// <summary>The profile that changes nothing.</summary>
    public static CompiledProfile Identity { get; } = new(Profile.DefaultId, new Profile());

    public static CompiledProfile Compile(string id, Profile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return new CompiledProfile(id, profile);
    }

    private static Binding? Resolve(Buttons source, ButtonMapping m)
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
            default:
                return null;
        }
    }
}
