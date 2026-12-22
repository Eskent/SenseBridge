namespace SenseBridge.Haptics;

/// <summary>
/// A second-order IIR filter (biquad) from the RBJ Audio EQ Cookbook, transposed direct form II. Haptics use a
/// high-pass to drop rumble the actuators cannot follow and a low-pass to keep the body of music, not its hiss.
/// No allocations; one instance per channel.
/// </summary>
public struct Biquad
{
    private float _b0, _b1, _b2, _a1, _a2, _z1, _z2;

    /// <summary>A filter that passes everything (the coefficients of "no filter").</summary>
    public static Biquad Pass => new() { _b0 = 1 };

    public static Biquad LowPass(double rate, double cutoff, double q = 0.7071) => Design(rate, cutoff, q, lowPass: true);

    public static Biquad HighPass(double rate, double cutoff, double q = 0.7071) => Design(rate, cutoff, q, lowPass: false);

    /// <summary>A band around <paramref name="centre"/>, peak gain 1 (RBJ constant 0 dB peak band-pass).</summary>
    public static Biquad BandPass(double rate, double centre, double q)
    {
        centre = Math.Clamp(centre, 1, rate * 0.45);
        var w0 = 2 * Math.PI * centre / rate;
        var alpha = Math.Sin(w0) / (2 * q);
        var a0 = 1 + alpha;
        return new Biquad
        {
            _b0 = (float)(alpha / a0),
            _b1 = 0,
            _b2 = (float)(-alpha / a0),
            _a1 = (float)(-2 * Math.Cos(w0) / a0),
            _a2 = (float)((1 - alpha) / a0),
        };
    }

    private static Biquad Design(double rate, double cutoff, double q, bool lowPass)
    {
        cutoff = Math.Clamp(cutoff, 1, rate * 0.45);
        var w0 = 2 * Math.PI * cutoff / rate;
        var cos = Math.Cos(w0);
        var alpha = Math.Sin(w0) / (2 * q);
        var a0 = 1 + alpha;
        var (b0, b1, b2) = lowPass
            ? ((1 - cos) / 2, 1 - cos, (1 - cos) / 2)
            : ((1 + cos) / 2, -(1 + cos), (1 + cos) / 2);
        return new Biquad
        {
            _b0 = (float)(b0 / a0),
            _b1 = (float)(b1 / a0),
            _b2 = (float)(b2 / a0),
            _a1 = (float)(-2 * cos / a0),
            _a2 = (float)((1 - alpha) / a0),
        };
    }

    public float Process(float x)
    {
        var y = _b0 * x + _z1;
        _z1 = _b1 * x - _a1 * y + _z2;
        _z2 = _b2 * x - _a2 * y;
        return y;
    }

    /// <summary>The gain at <paramref name="frequency"/> (for tests and the UI's curve).</summary>
    public readonly double Response(double rate, double frequency)
    {
        var w = 2 * Math.PI * frequency / rate;
        var (c1, s1, c2, s2) = (Math.Cos(w), Math.Sin(w), Math.Cos(2 * w), Math.Sin(2 * w));
        var nr = _b0 + _b1 * c1 + _b2 * c2;
        var ni = -(_b1 * s1 + _b2 * s2);
        var dr = 1 + _a1 * c1 + _a2 * c2;
        var di = -(_a1 * s1 + _a2 * s2);
        return Math.Sqrt((nr * nr + ni * ni) / (dr * dr + di * di));
    }
}

/// <summary>Keeps loud passages under full scale without harsh clipping: a soft knee above 0.8.</summary>
public static class SoftClip
{
    public static float Apply(float x)
    {
        var a = MathF.Abs(x);
        if (a <= 0.8f) return x;
        var over = a - 0.8f;
        var y = 0.8f + 0.2f * over / (over + 0.2f);
        return x < 0 ? -y : y;
    }
}
