using System.Text.Json.Serialization;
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

    /// <summary>Changed buttons by control name (<see cref="Protocol.Buttons"/> names: "Cross", "L2", "PaddleLeft"…).</summary>
    public Dictionary<string, ButtonMapping> Buttons { get; set; } = [];

    public StickMapping LeftStick { get; set; } = new();

    public StickMapping RightStick { get; set; } = new();

    public TriggerMapping LeftTrigger { get; set; } = new();

    public TriggerMapping RightTrigger { get; set; } = new();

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
