using System.Text.Json.Serialization;
using SenseBridge.Haptics;
using SenseBridge.Settings;
using SenseBridge.Virtual;

namespace SenseBridge.Profiles;

/// <summary>
/// A set of settings for a game or a task (SPEC §10.7): how games see the controller, what each control does, and
/// the lighting. One JSON file per profile in <c>settings\profiles\&lt;id&gt;.json</c>; the file name is the id.
/// Only changed controls are stored, so a file stays short and readable, and a control missing from it does what it
/// does on the controller. Bump <see cref="CurrentSchemaVersion"/> and add a step to <see cref="ProfileMigrations"/>
/// for every breaking change to this shape.
/// </summary>
// "set", not "init": see AppSettings. The window writes these files; the host only reads them.
public sealed record Profile
{
    public const int CurrentSchemaVersion = 1;

    /// <summary>The profile that is always there, and active when nothing else is.</summary>
    public const string DefaultId = "default";

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    /// <summary>Empty for the default profile until the user renames it: the window shows its localized name.</summary>
    public string Name { get; set; } = "";

    public List<string> Tags { get; set; } = [];

    /// <summary>
    /// What switches to this profile while it is in front: exe file names (<c>game.exe</c>), full exe paths, or
    /// install folders (every exe inside counts).
    /// </summary>
    public List<string> Games { get; set; } = [];

    public EmulationMode Emulation { get; set; } = EmulationMode.Off;

    public LightingSettings Lighting { get; set; } = new();

    /// <summary>Haptics from sound: the source and how it is shaped (SPEC §10.4).</summary>
    public HapticsSettings Haptics { get; set; } = new();

    /// <summary>Resistance and vibration of L2 and R2 while no game sets its own (SPEC §10.5).</summary>
    public AdaptiveTriggerSettings AdaptiveTriggers { get; set; } = new();

    /// <summary>Changed buttons by control name (<see cref="Protocol.Buttons"/> names: "Cross", "L2", "PaddleLeft"…).</summary>
    public Dictionary<string, ButtonMapping> Buttons { get; set; } = [];

    public StickMapping LeftStick { get; set; } = new();

    public StickMapping RightStick { get; set; } = new();

    public TriggerMapping LeftTrigger { get; set; } = new();

    public TriggerMapping RightTrigger { get; set; } = new();

    public GyroMapping Gyro { get; set; } = new();

    public TouchpadMapping Touchpad { get; set; } = new();

    /// <summary>Sequences a control can play (<see cref="MapAction.Macro"/>).</summary>
    public List<Macro> Macros { get; set; } = [];

    /// <summary>
    /// Imported and not yet confirmed by the user: keys, mouse, macros and switching with games stay off
    /// (<see cref="ProfileSafety.Restrict"/>). Import always sets it, whatever the file says; only the window clears it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Unconfirmed { get; set; }

    /// <summary>A deep copy (records copy lists and dictionaries by reference).</summary>
    public Profile Copy() => ProfileJson.Parse(ProfileJson.Write(this));
}

/// <summary>What pressing one control does.</summary>
public enum MapAction
{
    /// <summary>What it does on the controller.</summary>
    Default = 0,

    /// <summary>Nothing.</summary>
    Disabled,

    /// <summary>Another button of the virtual controller.</summary>
    Gamepad,

    /// <summary>A key or a combination, pressed in order and released in reverse.</summary>
    Keys,

    Mouse,

    /// <summary>Another profile, while held or until switched back.</summary>
    Profile,

    /// <summary>A recorded or written sequence of keys, mouse and gamepad presses with pauses.</summary>
    Macro,
}

/// <summary>When a mapped action is on.</summary>
public enum Activation
{
    /// <summary>While the control is held.</summary>
    Hold = 0,

    /// <summary>One press turns it on, the next turns it off. For <see cref="MapAction.Profile"/>: switch and stay.</summary>
    Toggle,
}

public enum MouseAction
{
    Left = 0,
    Right,
    Middle,
    Back,
    Forward,
    WheelUp,
    WheelDown,
}

public sealed record ButtonMapping
{
    public MapAction Action { get; set; }

    public Activation Activation { get; set; }

    /// <summary>For <see cref="MapAction.Gamepad"/>: the virtual controller's button, by DualSense name ("Cross", "L2"…).</summary>
    public string? Button { get; set; }

    /// <summary>For <see cref="MapAction.Keys"/>: key names from <see cref="Mapping.KeyCatalog"/> ("LeftCtrl", "C").</summary>
    public List<string>? Keys { get; set; }

    public MouseAction? Mouse { get; set; }

    /// <summary>For <see cref="MapAction.Profile"/>: the profile id.</summary>
    public string? Profile { get; set; }

    /// <summary>For <see cref="MapAction.Macro"/>: the macro's id in this profile.</summary>
    public string? Macro { get; set; }
}

/// <summary>Where a stick goes.</summary>
public enum StickOutput
{
    /// <summary>The same stick of the virtual controller.</summary>
    Default = 0,
    LeftStick,
    RightStick,
    Mouse,

    /// <summary>The D-pad, past half travel.</summary>
    Dpad,
    Disabled,
}

public enum DeadZoneShape
{
    /// <summary>By distance from the centre: diagonals keep their direction.</summary>
    Radial = 0,

    /// <summary>Each axis on its own: straight lines snap to the axes.</summary>
    Axial,
}

public sealed record StickMapping
{
    public StickOutput Output { get; set; }

    /// <summary>Inner dead zone, fraction of travel (0–0.9): smaller movement reads as centred.</summary>
    public double DeadZone { get; set; }

    /// <summary>Outer dead zone, fraction of travel (0–0.5) at the edge that already reads as full.</summary>
    public double OuterDeadZone { get; set; }

    public DeadZoneShape Shape { get; set; }

    /// <summary>Response curve exponent (0.3–3): 1 is linear, above 1 gives finer aim near the centre.</summary>
    public double Curve { get; set; } = 1;

    public bool InvertX { get; set; }

    public bool InvertY { get; set; }

    /// <summary>For <see cref="StickOutput.Mouse"/>: pointer speed at full tilt, pixels per second (100–5000).</summary>
    public double MouseSpeed { get; set; } = 1200;
}

/// <summary>Where turning the controller goes.</summary>
public enum GyroOutput
{
    Off = 0,
    Mouse,
    RightStick,
    LeftStick,
}

/// <summary>When the gyro moves anything.</summary>
public enum GyroActivation
{
    Always = 0,

    /// <summary>While <see cref="GyroMapping.Button"/> is held (aim with L2, for example).</summary>
    WhileHeld,

    /// <summary>Each press of <see cref="GyroMapping.Button"/> turns it on or off.</summary>
    Toggle,
}

/// <summary>Turning the controller as a mouse or a stick (SPEC §10.7). Turning left moves left; tilting up moves up.</summary>
public sealed record GyroMapping
{
    public GyroOutput Output { get; set; }

    public GyroActivation Activation { get; set; }

    /// <summary>The control for <see cref="GyroActivation.WhileHeld"/> and <see cref="GyroActivation.Toggle"/>.</summary>
    public string Button { get; set; } = "L2";

    /// <summary>Mouse: pixels per degree turned (1–60). Stick: how fast a turn tilts it fully (same scale).</summary>
    public double Sensitivity { get; set; } = 12;

    /// <summary>0–2: quick turns go further than slow ones, so aim stays fine and flicks reach far.</summary>
    public double Acceleration { get; set; }

    /// <summary>Turning slower than this (degrees per second, 0–10) is ignored: hand tremor and drift.</summary>
    public double DeadZone { get; set; } = 0.5;

    public bool InvertX { get; set; }

    public bool InvertY { get; set; }
}

/// <summary>What the touchpad does besides its click.</summary>
public enum TouchpadMode
{
    /// <summary>Games get the touches (DualShock 4); the click is a button.</summary>
    Default = 0,

    /// <summary>A finger moves the pointer; the click is a left click, with two fingers a right click.</summary>
    Mouse,

    /// <summary>The click does what the zone under the finger says.</summary>
    Zones,
}

/// <summary>The touchpad's click zones by layout.</summary>
public static class TouchZones
{
    public static IReadOnlyList<string> Halves { get; } = ["Left", "Right"];

    public static IReadOnlyList<string> Quadrants { get; } = ["TopLeft", "TopRight", "BottomLeft", "BottomRight"];

    public static bool InLayout(string zone, TouchZoneLayout layout) =>
        (layout == TouchZoneLayout.Halves ? Halves : Quadrants).Contains(zone);
}

public enum TouchZoneLayout
{
    /// <summary>Left and right.</summary>
    Halves = 0,

    /// <summary>Four corners.</summary>
    Quadrants,
}

public sealed record TouchpadMapping
{
    public TouchpadMode Mode { get; set; }

    /// <summary>Mouse: pointer pixels per touchpad unit (the pad is 1920 units wide), 0.1–3.</summary>
    public double Sensitivity { get; set; } = 0.6;

    public TouchZoneLayout Layout { get; set; }

    /// <summary>Zone name ("Left", "Right" or "TopLeft", "TopRight", "BottomLeft", "BottomRight") → what its click does.</summary>
    public Dictionary<string, ButtonMapping> Zones { get; set; } = [];
}

public enum MacroStepKind
{
    KeyDown = 0,
    KeyUp,
    MouseDown,
    MouseUp,
    Wheel,

    /// <summary>A virtual controller button goes down (it stays down until its PadUp or the macro ends).</summary>
    PadDown,
    PadUp,
    Wait,
}

/// <summary>One step of a macro.</summary>
public sealed record MacroStep
{
    public MacroStepKind Kind { get; set; }

    /// <summary>KeyDown, KeyUp: a <see cref="Mapping.KeyCatalog"/> name.</summary>
    public string? Key { get; set; }

    /// <summary>MouseDown, MouseUp (buttons) and Wheel (WheelUp, WheelDown).</summary>
    public MouseAction? Mouse { get; set; }

    /// <summary>PadDown, PadUp: a gamepad button by DualSense name.</summary>
    public string? Button { get; set; }

    /// <summary>Wait: milliseconds (1–10000).</summary>
    public int Ms { get; set; }
}

/// <summary>A sequence a control plays: everything it pressed is let go at the end.</summary>
public sealed record Macro
{
    /// <summary>Steps past this are left out when the macro runs.</summary>
    public const int MaxSteps = 64;

    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    public List<MacroStep> Steps { get; set; } = [];

    /// <summary>Plays again and again while its control is held; otherwise once per press.</summary>
    public bool RepeatWhileHeld { get; set; }
}

/// <summary>An adaptive trigger effect: a mode of <see cref="Triggers.TriggerModes"/> and its parameter values.</summary>
public sealed record TriggerEffectSettings
{
    public string Mode { get; set; } = "off";

    /// <summary>In the mode's parameter order; missing ones take the mode's defaults.</summary>
    public List<int> Values { get; set; } = [];
}

/// <summary>The profile's trigger effects; null leaves a trigger free (no resistance unless a game sets one).</summary>
public sealed record AdaptiveTriggerSettings
{
    public TriggerEffectSettings? L2 { get; set; }

    public TriggerEffectSettings? R2 { get; set; }
}

public sealed record TriggerMapping
{
    /// <summary>Inner dead zone (0–0.9). Pulled past it, the trigger also counts as pressed for button actions.</summary>
    public double DeadZone { get; set; }

    /// <summary>Outer dead zone (0–0.5): the last part of travel already reads as fully pulled.</summary>
    public double OuterDeadZone { get; set; }
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UseStringEnumConverter = true)]
[JsonSerializable(typeof(Profile))]
[JsonSerializable(typeof(ProfileState))]
internal sealed partial class ProfileJsonContext : JsonSerializerContext;
