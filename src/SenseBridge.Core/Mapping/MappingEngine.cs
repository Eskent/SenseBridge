using System.Diagnostics;
using SenseBridge.Profiles;
using SenseBridge.Protocol;

namespace SenseBridge.Mapping;

/// <summary>How a <see cref="MapAction.Profile"/> binding asks for another profile.</summary>
public enum ProfileRequest
{
    /// <summary>Switch and stay.</summary>
    Switch,

    /// <summary>Use the profile while the control is held…</summary>
    HoldBegin,

    /// <summary>…and go back when it is released.</summary>
    HoldEnd,
}

/// <summary>Receives profile requests from a controller's read thread. Must not block or allocate.</summary>
public interface IProfileSwitcher
{
    void Request(ProfileRequest kind, string? profileId);
}

/// <summary>
/// Applies a <see cref="CompiledProfile"/> to each input report of one controller (SPEC §10.7): the virtual
/// controller's state comes out, keys and mouse go to <see cref="IInputInjector"/>. Runs on the read thread for every
/// report, so it allocates nothing; one instance per controller, not thread-safe.
/// <para>No stuck keys: when the profile changes everything this engine holds is released, and every control still
/// held is ignored until it is let go, so the new profile never acts on half a press.</para>
/// </summary>
public sealed class MappingEngine(IInputInjector output, IProfileSwitcher? switcher = null)
{
    private const int MaxBindings = 32;
    private const double WheelDelayMs = 350, WheelRepeatMs = 80, MaxStepMs = 50;

    private readonly bool[] _on = new bool[MaxBindings];
    private readonly bool[] _toggled = new bool[MaxBindings];
    private readonly long[] _wheelNext = new long[MaxBindings];
    private CompiledProfile _profile = CompiledProfile.Identity;
    private Buttons _previous, _latched, _holdSource;
    private float _mouseX, _mouseY;
    private long _lastTimestamp;
    private bool _started;

    public CompiledProfile Profile => _profile;

    /// <summary>Maps <paramref name="input"/> into <paramref name="mapped"/>. <paramref name="timestamp"/> is <see cref="Stopwatch"/> ticks.</summary>
    public void Map(CompiledProfile profile, in ControllerState input, ref ControllerState mapped, long timestamp)
    {
        // The first report just adopts the profile: nothing is held yet that could stick.
        if (!_started) _profile = profile;
        else if (!ReferenceEquals(profile, _profile)) Switch(profile, input);
        _started = true;
        var p = _profile;
        var dtMs = _lastTimestamp == 0 ? 0 : Math.Min(MaxStepMs, (timestamp - _lastTimestamp) * 1000.0 / Stopwatch.Frequency);
        _lastTimestamp = timestamp;

        var pressed = Pressed(p, input);
        _latched &= pressed;
        var effective = pressed & ~_latched;

        // A temporary profile switch ends when its control is let go, whichever profile is active by then.
        if (_holdSource != Buttons.None && (pressed & _holdSource) == 0)
        {
            _holdSource = Buttons.None;
            switcher?.Request(ProfileRequest.HoldEnd, null);
        }

        mapped = input;
        mapped.Buttons = effective & p.Passthrough;
        mapped.L2 = (p.Passthrough & Buttons.L2) != 0 && (_latched & Buttons.L2) == 0 ? p.L2.Apply(input.L2) : (byte)0;
        mapped.R2 = (p.Passthrough & Buttons.R2) != 0 && (_latched & Buttons.R2) == 0 ? p.R2.Apply(input.R2) : (byte)0;
        mapped.LeftX = mapped.LeftY = mapped.RightX = mapped.RightY = 128;

        var bindings = p.Bindings;
        for (var i = 0; i < bindings.Length && i < MaxBindings; i++)
            Apply(i, bindings[i], p, input, effective, ref mapped, timestamp);
        _previous = effective;

        Sticks(p, input, ref mapped, dtMs);
    }

    /// <summary>Lets go of every key and mouse button this engine holds (profile change, disconnect, exit).</summary>
    public void ReleaseAll()
    {
        var bindings = _profile.Bindings;
        for (var i = 0; i < bindings.Length && i < MaxBindings; i++)
        {
            if (_on[i]) Release(bindings[i]);
            _on[i] = _toggled[i] = false;
        }
        _mouseX = _mouseY = 0;
    }

    private void Switch(CompiledProfile profile, in ControllerState input)
    {
        ReleaseAll();
        // Everything held now belongs to the old profile: ignore it until it is let go.
        _latched = Pressed(profile, input);
        _previous = Buttons.None;
        _profile = profile;
    }

    /// <summary>Held controls; the triggers count as pressed past their press point.</summary>
    private static Buttons Pressed(CompiledProfile p, in ControllerState s)
    {
        var pressed = s.Buttons & ~(Buttons.L2 | Buttons.R2);
        if (s.L2 > p.L2.PressPoint) pressed |= Buttons.L2;
        if (s.R2 > p.R2.PressPoint) pressed |= Buttons.R2;
        return pressed;
    }

    private void Apply(int i, Binding b, CompiledProfile p, in ControllerState input, Buttons effective, ref ControllerState mapped,
        long timestamp)
    {
        var down = (effective & b.Source) != 0;
        var wasDown = (_previous & b.Source) != 0;

        if (b.Action == MapAction.Profile)
        {
            if (down && !wasDown && switcher is not null)
            {
                if (b.Activation == Activation.Toggle) switcher.Request(ProfileRequest.Switch, b.Profile);
                else
                {
                    _holdSource = b.Source;
                    switcher.Request(ProfileRequest.HoldBegin, b.Profile);
                }
            }
            return;
        }

        bool on;
        if (b.Activation == Activation.Toggle)
        {
            if (down && !wasDown) _toggled[i] = !_toggled[i];
            on = _toggled[i];
        }
        else on = down;

        switch (b.Action)
        {
            case MapAction.Gamepad when on:
                mapped.Buttons |= b.Target;
                if (b.Target is Buttons.L2 or Buttons.R2)
                {
                    // A trigger moved onto a trigger keeps its analog travel; anything else pulls it fully.
                    var value = b.Activation == Activation.Hold && b.Source == Buttons.L2 ? p.L2.Apply(input.L2)
                        : b.Activation == Activation.Hold && b.Source == Buttons.R2 ? p.R2.Apply(input.R2)
                        : (byte)255;
                    if (b.Target == Buttons.L2) mapped.L2 = Math.Max(mapped.L2, value);
                    else mapped.R2 = Math.Max(mapped.R2, value);
                }
                break;
            case MapAction.Keys when on != _on[i]:
                if (on)
                {
                    foreach (var key in b.Keys) output.Key(key, true);
                }
                else Release(b);
                break;
            case MapAction.Mouse:
                if (b.Mouse is MouseAction.WheelUp or MouseAction.WheelDown)
                {
                    // One notch per press, then repeats while held.
                    if (on && (!_on[i] || timestamp >= _wheelNext[i]))
                    {
                        output.Wheel(b.Mouse == MouseAction.WheelUp ? 1 : -1);
                        _wheelNext[i] = timestamp + (long)((_on[i] ? WheelRepeatMs : WheelDelayMs) * Stopwatch.Frequency / 1000);
                    }
                }
                else if (on != _on[i]) output.MouseButton(b.Mouse, on);
                break;
        }
        _on[i] = on;
    }

    private void Release(Binding b)
    {
        if (b.Action == MapAction.Keys)
        {
            for (var k = b.Keys.Length - 1; k >= 0; k--) output.Key(b.Keys[k], false);
        }
        else if (b.Action == MapAction.Mouse && b.Mouse is not (MouseAction.WheelUp or MouseAction.WheelDown))
        {
            output.MouseButton(b.Mouse, false);
        }
    }

    private void Sticks(CompiledProfile p, in ControllerState input, ref ControllerState mapped, double dtMs)
    {
        float leftMag = -1, rightMag = -1;
        Stick(p.Left, input.LeftX, input.LeftY, StickOutput.LeftStick, ref mapped, ref leftMag, ref rightMag, dtMs);
        Stick(p.Right, input.RightX, input.RightY, StickOutput.RightStick, ref mapped, ref leftMag, ref rightMag, dtMs);
    }

    private void Stick(in StickConfig c, byte rawX, byte rawY, StickOutput own, ref ControllerState mapped, ref float leftMag,
        ref float rightMag, double dtMs)
    {
        var target = c.Output == StickOutput.Default ? own : c.Output;
        if (target == StickOutput.Disabled) return;

        float x, y;
        if (c.IsIdentity)
        {
            // Bit-exact pass-through to its own stick.
            WriteStick(target, rawX, rawY, Magnitude(StickMath.Normalize(rawX), StickMath.Normalize(rawY)), ref mapped, ref leftMag, ref rightMag);
            return;
        }
        StickMath.Shape(c, rawX, rawY, out x, out y);

        switch (target)
        {
            case StickOutput.LeftStick:
            case StickOutput.RightStick:
                WriteStick(target, StickMath.ToByte(x), StickMath.ToByte(y), Magnitude(x, y), ref mapped, ref leftMag, ref rightMag);
                break;
            case StickOutput.Mouse:
                _mouseX += (float)(x * c.MouseSpeed * dtMs / 1000);
                _mouseY += (float)(y * c.MouseSpeed * dtMs / 1000);
                var dx = (int)_mouseX;
                var dy = (int)_mouseY;
                if (dx != 0 || dy != 0)
                {
                    _mouseX -= dx;
                    _mouseY -= dy;
                    output.Move(dx, dy);
                }
                break;
            case StickOutput.Dpad:
                if (y < -0.5f) mapped.Buttons |= Buttons.DpadUp;
                if (y > 0.5f) mapped.Buttons |= Buttons.DpadDown;
                if (x < -0.5f) mapped.Buttons |= Buttons.DpadLeft;
                if (x > 0.5f) mapped.Buttons |= Buttons.DpadRight;
                break;
        }
    }

    /// <summary>Two sticks sent to one: the one pushed further wins.</summary>
    private static void WriteStick(StickOutput target, byte x, byte y, float magnitude, ref ControllerState mapped, ref float leftMag,
        ref float rightMag)
    {
        if (target == StickOutput.LeftStick)
        {
            if (magnitude <= leftMag) return;
            leftMag = magnitude;
            mapped.LeftX = x;
            mapped.LeftY = y;
        }
        else
        {
            if (magnitude <= rightMag) return;
            rightMag = magnitude;
            mapped.RightX = x;
            mapped.RightY = y;
        }
    }

    private static float Magnitude(float x, float y) => x * x + y * y;
}

/// <summary>Stick shaping shared by the engine and the Mapping page's preview.</summary>
public static class StickMath
{
    /// <summary>0–255 (centre 128) to −1…1 with the centre at exactly 0.</summary>
    public static float Normalize(byte v) => v >= 128 ? (v - 128) / 127f : (v - 128) / 128f;

    public static byte ToByte(float v) =>
        (byte)Math.Clamp(128 + MathF.Round(v * (v >= 0 ? 127 : 128)), 0, 255);

    /// <summary>Dead zones, curve and inversion of one stick, as the profile <paramref name="m"/> sets them.</summary>
    public static void Shape(StickMapping m, byte rawX, byte rawY, out float x, out float y) =>
        Shape(new StickConfig(m), rawX, rawY, out x, out y);

    internal static void Shape(in StickConfig c, byte rawX, byte rawY, out float x, out float y)
    {
        x = Normalize(rawX);
        y = Normalize(rawY);
        if (c.Radial)
        {
            var mag = MathF.Sqrt(x * x + y * y);
            if (mag <= c.Inner || mag == 0)
            {
                x = y = 0;
            }
            else
            {
                var s = Response(Math.Clamp((Math.Min(mag, c.Outer) - c.Inner) / (c.Outer - c.Inner), 0, 1), c.Curve);
                x = x / mag * s;
                y = y / mag * s;
            }
        }
        else
        {
            x = Axis(x, c);
            y = Axis(y, c);
        }
        if (c.InvertX) x = -x;
        if (c.InvertY) y = -y;
    }

    /// <summary>The response curve alone: 0–1 in, 0–1 out.</summary>
    public static float Response(float v, float curve) => curve == 1 ? v : MathF.Pow(v, curve);

    private static float Axis(float v, in StickConfig c)
    {
        var a = MathF.Abs(v);
        if (a <= c.Inner) return 0;
        var s = Response(Math.Clamp((Math.Min(a, c.Outer) - c.Inner) / (c.Outer - c.Inner), 0, 1), c.Curve);
        return v < 0 ? -s : s;
    }
}
