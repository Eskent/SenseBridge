using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SenseBridge.Protocol;
using SenseBridge.Theming;

namespace SenseBridge.Lighting;

/// <summary>What the lightbar does. SPEC §10.6 scenes (rainbow, breathing, battery colour) plus extra looks.</summary>
public enum LightEffect : byte
{
    Off = 0,

    /// <summary>One colour.</summary>
    Static = 1,

    /// <summary>Slow fade in and out; each breath takes the next palette colour.</summary>
    Breathe = 2,

    /// <summary>Hue cycle through vivid colours.</summary>
    Rainbow = 3,

    /// <summary>Smooth blend through the palette colours.</summary>
    Flow = 4,

    /// <summary>Double beat ("lub-dub"), the second colour is the resting glow.</summary>
    Heartbeat = 5,

    /// <summary>Slow, organic drift through the palette with a soft shimmer.</summary>
    Aurora = 6,

    /// <summary>Warm flicker between two colours.</summary>
    Candle = 7,

    /// <summary>Red → amber → green by charge; breathes while charging, blinks when low.</summary>
    Battery = 8,

    /// <summary>Dim base colour that flashes on presses and brightens with the triggers.</summary>
    Reactive = 9,
}

/// <summary>What the five player LEDs under the touchpad show.</summary>
public enum PlayerLedMode : byte
{
    Off = 0,

    /// <summary>A fixed pattern (bits 0-4).</summary>
    Pattern = 1,

    /// <summary>Charge as 1-5 LEDs; the next LED blinks while charging.</summary>
    Battery = 2,

    /// <summary>One LED sweeping left and right.</summary>
    Scanner = 3,

    /// <summary>Opens from the middle LED to all five and closes again.</summary>
    Wave = 4,
}

/// <summary>Up to four colours, stored inline so <see cref="LightingParams"/> stays a plain struct.</summary>
[InlineArray(Capacity)]
public struct LightPalette
{
    public const int Capacity = 4;
    private Rgb _c0;
}

/// <summary>
/// Lighting settings as a plain struct: it crosses the pipe as raw bytes (like <see cref="OutputState"/>) and drives
/// <see cref="LightingEngine"/> without allocations. <see cref="Settings.LightingSettings"/> is the JSON form.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct LightingParams
{
    public LightEffect Effect;

    /// <summary>Used entries of <see cref="Colors"/>, 0-4.</summary>
    public byte ColorCount;

    /// <summary>Lightbar brightness, percent 0-100.</summary>
    public byte Brightness;

    public PlayerLedMode PlayerLeds;

    /// <summary>Bits 0-4 for <see cref="PlayerLedMode.Pattern"/>.</summary>
    public byte PlayerLedPattern;

    public MuteLed MuteLed;

    /// <summary>Animation speed multiplier, 0.25-3 (1 = normal).</summary>
    public float Speed;

    public LightPalette Colors;
}
