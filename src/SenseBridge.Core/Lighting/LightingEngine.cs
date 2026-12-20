using SenseBridge.Protocol;
using SenseBridge.Theming;

namespace SenseBridge.Lighting;

/// <summary>
/// Turns <see cref="LightingParams"/> into lightbar, player LED and mute LED values at a moment in time.
/// <para>
/// One instance per settings change; <see cref="Apply"/> is allocation-free. SenseBridge.Host runs it at 60 Hz for
/// every controller, and the window runs the same code for its previews, so a preview always matches the controller.
/// Colours blend in OKLab (Björn Ottosson, 2020): mixes stay vivid instead of turning grey or muddy halfway.
/// </para>
/// </summary>
public sealed class LightingEngine
{
    /// <summary>
    /// Player LED byte bit 5: switch instantly instead of fading in (SDL's DualSense driver sets it; PROTOCOL.md §4.2,
    /// ⚠ untested on hardware). Used by the animated LED modes so a sweep looks crisp.
    /// </summary>
    public const byte PlayerLedsInstant = 0x20;

    /// <summary>Used when an effect needs a colour and the palette is empty.</summary>
    public static Rgb FallbackColor { get; } = new(0x1F, 0x4B, 0xFF);

    private const double TwoPi = Math.PI * 2;
    private const double BreathPeriod = 4.0, RainbowPeriod = 8.0, FlowSegment = 2.5, HeartPeriod = 0.85;
    private const double ScannerPeriod = 1.6, WavePeriod = 1.5, FlashDecay = 0.32;

    // Vivid anchors for the rainbow, blended in OKLab with equal time per segment.
    private static readonly Rgb[] RainbowAnchors =
    [
        new(0xFF, 0x00, 0x40), new(0xFF, 0x6A, 0x00), new(0xFF, 0xD0, 0x00), new(0x00, 0xFF, 0x5A),
        new(0x00, 0xE5, 0xFF), new(0x00, 0x50, 0xFF), new(0x8A, 0x2B, 0xFF), new(0xFF, 0x00, 0xC8),
    ];
    private static readonly Rgb[] RainbowTable = BuildRainbow(512);
    private static readonly Lab BatteryLow = ToLab(new Rgb(0xFF, 0x1A, 0x1A));
    private static readonly Lab BatteryMid = ToLab(new Rgb(0xFF, 0xB0, 0x00));
    private static readonly Lab BatteryHigh = ToLab(new Rgb(0x00, 0xFF, 0x55));
    private static readonly Lab White = ToLab(new Rgb(0xFF, 0xFF, 0xFF));
    private static readonly byte[] WaveFrames = [0b00100, 0b01110, 0b11111, 0b01110, 0b00100, 0b00000];

    private readonly LightingParams _p;
    private readonly Lab[] _lab = new Lab[LightPalette.Capacity];
    private readonly Rgb[] _rgb = new Rgb[LightPalette.Capacity];
    private readonly int _count;
    private readonly double _speed;
    private readonly double _brightness;

    public LightingEngine(in LightingParams parameters)
    {
        _p = parameters;
        _count = Math.Clamp((int)parameters.ColorCount, 0, LightPalette.Capacity);
        for (var i = 0; i < LightPalette.Capacity; i++)
        {
            var c = i < _count ? parameters.Colors[i] : FallbackColor;
            _rgb[i] = c with { A = 255 };
            _lab[i] = ToLab(c);
        }
        _speed = float.IsFinite(parameters.Speed) ? Math.Clamp(parameters.Speed, 0.1, 5) : 1;
        _brightness = Math.Clamp((int)parameters.Brightness, 0, 100) / 100.0;
    }

    public LightingParams Parameters => _p;

    /// <summary>True when the output changes over time, so the caller has to keep calling <see cref="Apply"/>.</summary>
    public bool IsAnimated =>
        _p.Effect is not (LightEffect.Off or LightEffect.Static) ||
        _p.PlayerLeds is PlayerLedMode.Battery or PlayerLedMode.Scanner or PlayerLedMode.Wave;

    /// <summary>The scene's main colour for the app accent, or null to follow the live lightbar.</summary>
    public Rgb? KeyColor => _p.Effect switch
    {
        LightEffect.Off or LightEffect.Rainbow or LightEffect.Battery => null,
        _ => _rgb[0],
    };

    /// <summary>Per-controller memory for effects that react to input. Start with <c>default</c>.</summary>
    public struct Channel
    {
        internal Buttons LastButtons;
        internal double Flash;
        internal double LastTime;
    }

    /// <summary>Writes lightbar, player LEDs and mute LED into <paramref name="output"/>; other fields are kept.</summary>
    public void Apply(double seconds, in ControllerState input, ref Channel channel, ref OutputState output)
    {
        var c = Lightbar(seconds, input, ref channel);
        output.LightbarR = c.R;
        output.LightbarG = c.G;
        output.LightbarB = c.B;
        output.PlayerLeds = PlayerLeds(seconds, input);
        output.MuteLed = _p.MuteLed;
    }

    /// <summary>Lightbar colour at <paramref name="seconds"/>, brightness applied.</summary>
    public Rgb Lightbar(double seconds, in ControllerState input, ref Channel channel)
    {
        var x = seconds * _speed;
        var c = _p.Effect switch
        {
            LightEffect.Static => _rgb[0],
            LightEffect.Breathe => Breathe(x),
            LightEffect.Rainbow => Rainbow(x),
            LightEffect.Flow => Flow(x),
            LightEffect.Heartbeat => Heartbeat(x),
            LightEffect.Aurora => Aurora(x),
            LightEffect.Candle => Candle(x),
            LightEffect.Battery => Battery(seconds, input),
            LightEffect.Reactive => Reactive(seconds, input, ref channel),
            _ => new Rgb(0, 0, 0),
        };
        return Dim(c, _brightness);
    }

    /// <summary>Player LED byte: bits 0-4 are the LEDs, <see cref="PlayerLedsInstant"/> for animated modes.</summary>
    public byte PlayerLeds(double seconds, in ControllerState input)
    {
        switch (_p.PlayerLeds)
        {
            case PlayerLedMode.Pattern:
                return (byte)(_p.PlayerLedPattern & 0x1F);
            case PlayerLedMode.Battery:
                {
                    var lit = Math.Clamp((input.BatteryPercent + 19) / 20, 1, 5);
                    var bits = (1 << lit) - 1;
                    if (input.Charging == ChargingState.Charging && lit < 5 && Frac(seconds) < 0.5) bits |= 1 << lit;
                    return (byte)(bits | PlayerLedsInstant);
                }
            case PlayerLedMode.Scanner:
                {
                    var p = Frac(seconds * _speed / ScannerPeriod);
                    var sweep = p < 0.5 ? p * 2 : 2 - p * 2;
                    return (byte)((1 << (int)Math.Round(sweep * 4)) | PlayerLedsInstant);
                }
            case PlayerLedMode.Wave:
                {
                    var frame = (int)(Frac(seconds * _speed / WavePeriod) * WaveFrames.Length);
                    return (byte)(WaveFrames[Math.Min(frame, WaveFrames.Length - 1)] | PlayerLedsInstant);
                }
            default:
                return 0;
        }
    }

    // ── Effects (x = seconds × speed) ─────────────────────────────────────

    private Rgb Breathe(double x)
    {
        var phase = x / BreathPeriod;
        var cycle = (long)Math.Floor(phase);
        var e = 0.5 - 0.5 * Math.Cos(TwoPi * (phase - cycle));
        // The colour changes at the darkest point, so the switch is never visible.
        return Dim(_rgb[Index(cycle)], 0.04 + 0.96 * Math.Pow(e, 1.6));
    }

    private static Rgb Rainbow(double x) => RainbowTable[(int)(Frac(x / RainbowPeriod) * RainbowTable.Length) % RainbowTable.Length];

    private Rgb Flow(double x)
    {
        if (_count <= 1) return _rgb[0];
        var pos = x / FlowSegment;
        var segment = (long)Math.Floor(pos);
        var i = Index(segment);
        return FromLab(Lerp(_lab[i], _lab[(i + 1) % _count], Smoother(pos - segment)));
    }

    private Rgb Heartbeat(double x)
    {
        var f = Frac(x / HeartPeriod);
        var beat = Math.Max(Bump(f, 0.08, 0.045), 0.6 * Bump(f, 0.30, 0.055));
        // Two colours: the second is the resting glow. One colour: fade it down between beats.
        return _count >= 2 ? FromLab(Lerp(_lab[1], _lab[0], beat)) : Dim(_rgb[0], 0.08 + 0.92 * beat);
    }

    private Rgb Aurora(double x)
    {
        var n = Math.Max(1, _count);
        var pos = Fbm(x * 0.16) * n * 1.5 + x * 0.05;
        var segment = (long)Math.Floor(pos);
        var i = Index(segment);
        var c = n == 1 ? _lab[0] : Lerp(_lab[i], _lab[(i + 1) % n], Smooth(pos - segment));
        return Dim(FromLab(c), 0.62 + 0.38 * Fbm(x * 0.7 + 37.0));
    }

    private Rgb Candle(double x)
    {
        var c = _count >= 2 ? Lerp(_lab[0], _lab[1], Fbm(x * 0.9 + 3.0)) : _lab[0];
        var flicker = 0.6 * Fbm(x * 2.2 + 50.0) + 0.4 * Noise(x * 9.0 + 90.0);
        var draught = 1 - 0.3 * SmoothStep(0.72, 0.9, Noise(x * 0.6 + 200.0));
        return Dim(FromLab(c), (0.5 + 0.5 * flicker) * draught);
    }

    private static Rgb Battery(double seconds, in ControllerState input)
    {
        var pct = Math.Clamp((int)input.BatteryPercent, 0, 100) / 100.0;
        var c = FromLab(pct < 0.5
            ? Lerp(BatteryLow, BatteryMid, Smooth(pct / 0.5))
            : Lerp(BatteryMid, BatteryHigh, Smooth((pct - 0.5) / 0.5)));
        if (input.Charging == ChargingState.Charging)
            return Dim(c, 0.35 + 0.65 * (0.5 - 0.5 * Math.Cos(TwoPi * seconds / 2.6)));
        if (input.Charging == ChargingState.Discharging && pct <= 0.15)
            return Dim(c, Frac(seconds / 1.2) < 0.5 ? 1 : 0.12);
        return c;
    }

    private Rgb Reactive(double seconds, in ControllerState input, ref Channel ch)
    {
        var dt = Math.Clamp(seconds - ch.LastTime, 0, 0.25);
        ch.LastTime = seconds;
        ch.Flash *= Math.Exp(-dt / FlashDecay);
        if (ch.Flash < 0.004) ch.Flash = 0; // settle exactly on the base colour
        // Triggers brighten the bar through their analog value, so their digital bits do not flash it.
        var pressed = input.Buttons & ~ch.LastButtons & ~(Buttons.L2 | Buttons.R2);
        ch.LastButtons = input.Buttons;
        if (pressed != Buttons.None) ch.Flash = 1;

        var flash = _count >= 2 ? _lab[1] : Lerp(_lab[0], White, 0.65);
        var trigger = Math.Max(input.L2, input.R2) / 255.0;
        return Dim(FromLab(Lerp(_lab[0], flash, ch.Flash)), 0.28 + 0.72 * Math.Max(trigger, ch.Flash));
    }

    private int Index(long n) => _count <= 1 ? 0 : (int)(((n % _count) + _count) % _count);

    // ── Maths ─────────────────────────────────────────────────────────────

    private readonly record struct Lab(double L, double A, double B);

    private static Lab ToLab(Rgb c)
    {
        double r = ColorMath.Linear(c.R), g = ColorMath.Linear(c.G), b = ColorMath.Linear(c.B);
        var l = Math.Cbrt(0.4122214708 * r + 0.5363325363 * g + 0.0514459929 * b);
        var m = Math.Cbrt(0.2119034982 * r + 0.6806995451 * g + 0.1073969566 * b);
        var s = Math.Cbrt(0.0883024619 * r + 0.2817188376 * g + 0.6299787005 * b);
        return new Lab(0.2104542553 * l + 0.7936177850 * m - 0.0040720468 * s,
            1.9779984951 * l - 2.4285922050 * m + 0.4505937099 * s,
            0.0259040371 * l + 0.7827717662 * m - 0.8086757660 * s);
    }

    private static Rgb FromLab(in Lab c)
    {
        var l = c.L + 0.3963377774 * c.A + 0.2158037573 * c.B;
        var m = c.L - 0.1055613458 * c.A - 0.0638541728 * c.B;
        var s = c.L - 0.0894841775 * c.A - 1.2914855480 * c.B;
        l = l * l * l;
        m = m * m * m;
        s = s * s * s;
        return new Rgb(
            ColorMath.Encode(Math.Clamp(4.0767416621 * l - 3.3077115913 * m + 0.2309699292 * s, 0, 1)),
            ColorMath.Encode(Math.Clamp(-1.2684380046 * l + 2.6097574011 * m - 0.3413193965 * s, 0, 1)),
            ColorMath.Encode(Math.Clamp(-0.0041960863 * l - 0.7034186147 * m + 1.7076147010 * s, 0, 1)));
    }

    private static Lab Lerp(in Lab a, in Lab b, double t) =>
        new(a.L + (b.L - a.L) * t, a.A + (b.A - a.A) * t, a.B + (b.B - a.B) * t);

    /// <summary>Scales the colour; <paramref name="k"/> 0-1.</summary>
    private static Rgb Dim(Rgb c, double k)
    {
        if (k >= 1) return c;
        return new Rgb((byte)Math.Round(c.R * k), (byte)Math.Round(c.G * k), (byte)Math.Round(c.B * k));
    }

    private static Rgb[] BuildRainbow(int size)
    {
        var anchors = new Lab[RainbowAnchors.Length];
        for (var i = 0; i < anchors.Length; i++) anchors[i] = ToLab(RainbowAnchors[i]);
        var table = new Rgb[size];
        for (var k = 0; k < size; k++)
        {
            var pos = (double)k / size * anchors.Length;
            var i = (int)pos;
            table[k] = FromLab(Lerp(anchors[i], anchors[(i + 1) % anchors.Length], pos - i));
        }
        return table;
    }

    private static double Frac(double x) => x - Math.Floor(x);

    private static double Smooth(double t) => t * t * (3 - 2 * t);

    private static double Smoother(double t) => t * t * t * (t * (6 * t - 15) + 10);

    private static double SmoothStep(double edge0, double edge1, double x) => Smooth(Math.Clamp((x - edge0) / (edge1 - edge0), 0, 1));

    private static double Bump(double x, double center, double width)
    {
        var d = (x - center) / width;
        return Math.Exp(-d * d);
    }

    /// <summary>Deterministic hash of an integer to 0-1.</summary>
    private static double Hash(long n)
    {
        unchecked
        {
            var x = (uint)n ^ (uint)(n >> 32);
            x *= 0x9E3779B1u;
            x ^= x >> 15;
            x *= 0x85EBCA77u;
            x ^= x >> 13;
            x *= 0xC2B2AE3Du;
            x ^= x >> 16;
            return x / (double)uint.MaxValue;
        }
    }

    /// <summary>Smooth 1-D value noise, 0-1.</summary>
    private static double Noise(double x)
    {
        var i = (long)Math.Floor(x);
        var f = Smooth(x - i);
        var a = Hash(i);
        return a + (Hash(i + 1) - a) * f;
    }

    /// <summary>Three octaves of <see cref="Noise"/>, 0-1.</summary>
    private static double Fbm(double x) =>
        0.6 * Noise(x) + 0.3 * Noise(x * 2.03 + 17.1) + 0.1 * Noise(x * 4.11 + 41.7);
}
