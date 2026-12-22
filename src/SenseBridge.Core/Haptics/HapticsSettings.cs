namespace SenseBridge.Haptics;

/// <summary>Where the actuators' sound comes from (SPEC §10.4).</summary>
public enum HapticsSource
{
    /// <summary>No sound: the controller turns classic rumble into vibration itself.</summary>
    Off = 0,

    /// <summary>What the PC plays on its default sound device.</summary>
    System,

    /// <summary>What one chosen sound device plays, or records (a microphone, a virtual cable).</summary>
    Device,

    /// <summary>The haptics a game writes to the virtual DualSense: its sound channels 3 and 4, as they are.</summary>
    Game,

    /// <summary>What one program plays, and nothing else (Windows' process loopback, Windows 11).</summary>
    App,
}

/// <summary>How sound becomes haptics, per profile (SPEC §10.4).</summary>
// "set", not "init": profiles are source-generated JSON, see AppSettings.
public sealed record HapticsSettings
{
    public HapticsSource Source { get; set; }

    /// <summary>For <see cref="HapticsSource.Device"/>: the Windows sound device's id.</summary>
    public string? Device { get; set; }

    /// <summary>
    /// For <see cref="HapticsSource.App"/>: the program's file name ("game.exe"); empty for the game that switched this
    /// profile on.
    /// </summary>
    public string? App { get; set; }

    /// <summary>0–2 (200 %).</summary>
    public double Gain { get; set; } = 1;

    /// <summary>High-pass cutoff in Hz (10–200): the lowest rumble, which the actuators only buzz at, is dropped.</summary>
    public double HighPass { get; set; } = 20;

    /// <summary>Low-pass cutoff in Hz (60–1000): detail above it is dropped, so voices and hiss do not buzz.</summary>
    public double LowPass { get; set; } = 400;

    /// <summary>Left and right actuators follow their own channel; otherwise both get the mix.</summary>
    public bool Stereo { get; set; } = true;

    /// <summary>−1 (left only) … 1 (right only).</summary>
    public double Balance { get; set; }

    /// <summary>
    /// Games' classic rumble plays on the actuators while sound drives them (the controller ignores its motor fields
    /// meanwhile, so it would be lost). 0–2.
    /// </summary>
    public double Rumble { get; set; } = 1;

    /// <summary>How much sound waits for the controller, in ms (5–60): less is quicker, more survives a busy PC.</summary>
    public int BufferMs { get; set; } = 10;

    /// <summary>A click on the actuators when a button goes down, 0 (off) – 1.</summary>
    public double ButtonClicks { get; set; }

    /// <summary>Ticks on the actuators as a trigger travels, like a ratchet, 0 (off) – 1.</summary>
    public double TriggerTicks { get; set; }

    /// <summary>A bump on the actuators when a stick reaches its edge, 0 (off) – 1.</summary>
    public double StickBumps { get; set; }

    /// <summary>The triggers vibrate with a game's classic rumble: L2 with the heavy motor, R2 with the light one.</summary>
    public bool RumbleToTriggers { get; set; }

    /// <summary>The triggers vibrate with the haptics' loudness: L2 with the left actuator, R2 with the right.</summary>
    public bool HapticsToTriggers { get; set; }
}
