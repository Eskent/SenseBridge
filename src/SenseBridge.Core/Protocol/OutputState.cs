using System.Runtime.CompilerServices;

namespace SenseBridge.Protocol;

/// <summary>11-byte trigger effect block. PROTOCOL.md §5.</summary>
[InlineArray(Size)]
public struct TriggerEffect
{
    public const int Size = 11;
    private byte _e0;

    /// <summary>Mode 0x05 = "off, return the trigger stop to neutral".</summary>
    public static TriggerEffect Off
    {
        get
        {
            var e = new TriggerEffect();
            e[0] = 0x05;
            return e;
        }
    }

    public readonly bool SequenceEquals(in TriggerEffect other) =>
        ((ReadOnlySpan<byte>)this).SequenceEqual(other);
}

public enum MuteLed : byte
{
    Off = 0,
    On = 1,
    Pulse = 2,
}

/// <summary>Where a wired DualSense plays sound (PROTOCOL.md §4.4).</summary>
public enum SoundRoute : byte
{
    /// <summary>No audio fields: the controller keeps what it has (after power-on: the headset jack).</summary>
    Untouched = 0,

    /// <summary>The right channel to the built-in speaker, the headset jack muted.</summary>
    Speaker,

    /// <summary>Both channels to the headset jack, the speaker silent.</summary>
    Headset,

    /// <summary>Nothing plays.</summary>
    Muted,
}

/// <summary>Everything we can set on the controller. Builders turn this into a report.</summary>
public struct OutputState
{
    /// <summary>Low-frequency (left, strong) motor 0..255.</summary>
    public byte RumbleLeft;

    /// <summary>High-frequency (right, weak) motor 0..255.</summary>
    public byte RumbleRight;

    public byte LightbarR, LightbarG, LightbarB;

    /// <summary>Bits 0-4: the five player LEDs (DualSense only); bit 5: switch instantly instead of fading in (⚠ untested).</summary>
    public byte PlayerLeds;

    public MuteLed MuteLed;

    public TriggerEffect LeftTrigger;
    public TriggerEffect RightTrigger;

    /// <summary>
    /// Sound drives the actuators (HD haptics through the controller's sound device, USB): the motor fields are left
    /// unmarked, because a report that marks them, even at zero, puts the firmware into rumble emulation and the
    /// actuators then ignore the sound (PROTOCOL.md §11; DSZ). Rumble values are not sent meanwhile.
    /// </summary>
    public bool AudioHaptics;

    /// <summary>Where sound plays (USB DualSense), and how loud the speaker and the headset are, 0–100.</summary>
    public SoundRoute Sound;

    public byte SpeakerVolume, HeadsetVolume;

    public static OutputState Default
    {
        get
        {
            var s = new OutputState
            {
                LightbarB = 64,
                PlayerLeds = 0b00100, // middle LED
                LeftTrigger = TriggerEffect.Off,
                RightTrigger = TriggerEffect.Off,
            };
            return s;
        }
    }
}
