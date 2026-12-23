using System.Text.Json.Serialization;
using SenseBridge.Lighting;
using SenseBridge.Protocol;
using SenseBridge.Theming;

namespace SenseBridge.Settings;

/// <summary>
/// Everything the user can configure that is not a profile. Stored as JSON in %APPDATA%\SenseBridge\settings.json.
/// Bump <see cref="CurrentSchemaVersion"/> and add a step to <see cref="SettingsMigrations"/> for every
/// breaking change to this shape.
/// </summary>
// Properties use "set" (not "init"): the System.Text.Json source generator assigns init-only properties through an
// object initializer and would write null over the defaults of sections missing from an older settings file.
public sealed record AppSettings
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    /// <summary>"system", "en" or "uk" (Ukrainian).</summary>
    public string Language { get; set; } = "system";

    public GeneralSettings General { get; set; } = new();

    public AppearanceSettings Appearance { get; set; } = new();

    public PrivacySettings Privacy { get; set; } = new();

    public DeveloperSettings Developer { get; set; } = new();

    public UpdateSettings Updates { get; set; } = new();

    public SoundSettings Sound { get; set; } = new();

    public NotificationSettings Notifications { get; set; } = new();

    /// <summary>
    /// Lighting from before profiles existed. Profiles own lighting since Phase 4: this only seeds the default profile
    /// when it is created, and the window drops it on its next save.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LightingSettings? Lighting { get; set; }

    /// <summary>Where the window was when it last closed; null until then.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WindowSettings? Window { get; set; }
}

/// <summary>The window's normal (not maximised) bounds in screen pixels, and whether it was maximised.</summary>
public sealed record WindowSettings
{
    public int Left { get; set; }
    public int Top { get; set; }
    public int Right { get; set; }
    public int Bottom { get; set; }
    public bool Maximized { get; set; }
}

/// <summary>Lightbar, player LEDs and mute LED of a profile.</summary>
public sealed record LightingSettings
{
    /// <summary>Id of the chosen <see cref="LightingScenes"/> entry, or "custom" after edits.</summary>
    public string Scene { get; set; } = "bridge";

    public LightEffect Effect { get; set; } = LightEffect.Static;

    /// <summary>Up to four #RRGGBB colours.</summary>
    public List<string> Colors { get; set; } = ["#1F4BFF"];

    /// <summary>Animation speed multiplier, 0.25-3.</summary>
    public double Speed { get; set; } = 1;

    /// <summary>Lightbar brightness, percent.</summary>
    public int Brightness { get; set; } = 100;

    public PlayerLedMode PlayerLeds { get; set; } = PlayerLedMode.Pattern;

    /// <summary>Bits 0-4 for <see cref="PlayerLedMode.Pattern"/>; the default is the middle LED.</summary>
    public int PlayerLedPattern { get; set; } = 0b00100;

    public MuteLed MuteLed { get; set; } = MuteLed.Off;

    /// <summary>The struct the engine and the pipe use. Unreadable colours are skipped.</summary>
    public LightingParams ToParams()
    {
        var p = new LightingParams
        {
            Effect = Effect,
            Brightness = (byte)Math.Clamp(Brightness, 0, 100),
            PlayerLeds = PlayerLeds,
            PlayerLedPattern = (byte)(PlayerLedPattern & 0x1F),
            MuteLed = MuteLed,
            Speed = (float)(double.IsFinite(Speed) ? Math.Clamp(Speed, 0.25, 3) : 1),
        };
        var count = 0;
        foreach (var hex in Colors ?? [])
        {
            if (count == LightPalette.Capacity) break;
            try
            {
                p.Colors[count] = Rgb.Parse(hex);
                count++;
            }
            catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentNullException)
            {
                // Hand-edited file: skip the bad entry.
            }
        }
        p.ColorCount = (byte)count;
        return p;
    }
}

public sealed record GeneralSettings
{
    /// <summary>Closing the window keeps SenseBridge running in the tray (on by default).</summary>
    public bool CloseToTray { get; set; } = true;

    /// <summary>First-run onboarding finished (SPEC §8.8).</summary>
    public bool OnboardingDone { get; set; }

    /// <summary>
    /// The controller drives the window while it is in front (SPEC §8.10): D-pad and stick move, ✕ selects, ○ goes back,
    /// L1/R1 switch pages. Keys and mouse from profiles pause meanwhile, so a press never does two things.
    /// </summary>
    public bool GamepadNavigation { get; set; }

    /// <summary>A light haptic click for each step and press while the controller drives the window.</summary>
    public bool UiHaptics { get; set; } = true;

    /// <summary>The note that Windows runs every program as administrator here was shown once.</summary>
    public bool AdminNoticeShown { get; set; }

    /// <summary>The tray icon said once that closing the window keeps SenseBridge running.</summary>
    public bool TrayHintShown { get; set; }
}

/// <summary>Where a wired controller's sound goes.</summary>
public enum SoundOutput
{
    /// <summary>The headset when one is plugged into the controller, otherwise its speaker.</summary>
    Auto = 0,
    Speaker,
    Headset,

    /// <summary>SenseBridge leaves the controller's own setting alone.</summary>
    Untouched,
}

/// <summary>The controller's speaker, headset jack and microphone (SPEC §10.8), for every profile.</summary>
public sealed record SoundSettings
{
    public SoundOutput Output { get; set; }

    /// <summary>0–100 %.</summary>
    public int SpeakerVolume { get; set; } = 80;

    /// <summary>0–100 %.</summary>
    public int HeadsetVolume { get; set; } = 60;

    /// <summary>What the PC plays also plays on the controller (a wired one).</summary>
    public bool PcSound { get; set; }

    /// <summary>The Mute button mutes and unmutes the PC's microphone, and its light shows when it is muted.</summary>
    public bool MuteButtonMutesMic { get; set; } = true;
}

public sealed record AppearanceSettings
{
    /// <summary>"graphite" (default) or "white": body color of the gamepad drawing (SPEC §8.7).</summary>
    public string BodyColor { get; set; } = "graphite";

    /// <summary>Keep the brand accent instead of following the lightbar color (SPEC §8.4).</summary>
    public bool FixedAccent { get; set; }

    /// <summary>Instant or short fades instead of motion (SPEC §8.6). Windows' own setting is honored too.</summary>
    public bool ReduceMotion { get; set; }

    /// <summary>Mica backdrop; off gives solid surfaces. Windows' transparency setting is honored too.</summary>
    public bool Transparency { get; set; } = true;

    /// <summary>Tilt the gamepad drawing with the gyro (SPEC §8.7).</summary>
    public bool GyroTilt { get; set; } = true;
}

public sealed record PrivacySettings
{
    /// <summary>Mask MAC, serials, user name and profile paths in UI, logs and diagnostics (SPEC §11). On by default.</summary>
    public bool MaskPersonalData { get; set; } = true;
}

public sealed record DeveloperSettings
{
    /// <summary>Show the performance overlay (Ctrl+Shift+P toggles it).</summary>
    public bool PerformanceOverlay { get; set; }
}

/// <summary>Notifications from the tray icon; each can be turned off, and none shows while a game runs full screen.</summary>
public sealed record NotificationSettings
{
    public bool LowBattery { get; set; } = true;
    public bool EmulationFailed { get; set; } = true;
    public bool OtherPrograms { get; set; } = true;
}

public sealed record UpdateSettings
{
    /// <summary>Off by default: the app makes no network requests unless the user turns this on (SPEC §3.6).</summary>
    public bool CheckForUpdates { get; set; }

    /// <summary>When GitHub was last asked; once a day is enough.</summary>
    public DateTimeOffset? LastChecked { get; set; }
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never, UseStringEnumConverter = true)]
[JsonSerializable(typeof(AppSettings))]
internal sealed partial class SettingsJsonContext : JsonSerializerContext;
