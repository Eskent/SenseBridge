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
/// <para>Gyro and touchpad as a mouse, touchpad click zones and macros run here too, timed by the reports
/// (a USB DualSense reports every 4 ms).</para>
/// </summary>
public sealed class MappingEngine(IInputInjector output, IProfileSwitcher? switcher = null)
{
    private const int MaxBindings = 32;
    private const double WheelDelayMs = 350, WheelRepeatMs = 80, MaxStepMs = 50;

    /// <summary>Gyro to stick: this many "pixels per second" at the chosen sensitivity tilt the stick fully.</summary>
    private const float GyroFullTilt = 300;

    private readonly bool[] _on = new bool[MaxBindings];
    private readonly bool[] _toggled = new bool[MaxBindings];
    private readonly long[] _wheelNext = new long[MaxBindings];
    private readonly bool[] _macroRunning = new bool[MaxBindings];
    private readonly int[] _macroStep = new int[MaxBindings];
    private readonly long[] _macroNext = new long[MaxBindings];
    private readonly ulong[] _macroDown = new ulong[MaxBindings];
    private readonly Buttons[] _macroPad = new Buttons[MaxBindings];
    private CompiledProfile _profile = CompiledProfile.Identity;
    private Buttons _previous, _latched, _holdSource, _zoneHeld;
    private float _mouseX, _mouseY;
    private long _lastTimestamp;
    private bool _started;
    private bool _gyroOn, _gyroButtonWas;
    private bool _touching, _touchClick;
    private byte _touchId;
    private ushort _touchX, _touchY;
    private MouseAction _touchButton;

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
        if (p.Touch.Mode == TouchpadMode.Zones) pressed = Zones(p, input, pressed);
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
        RunMacros(bindings, ref mapped, timestamp);

        Sticks(p, input, ref mapped, dtMs);
        Gyro(p, input, pressed, ref mapped, dtMs);
        if (p.Touch.Mode == TouchpadMode.Mouse) TouchMouse(p, input, effective, ref mapped);
    }

    /// <summary>Lets go of every key and mouse button this engine holds (profile change, disconnect, exit).</summary>
    public void ReleaseAll()
    {
        var bindings = _profile.Bindings;
        for (var i = 0; i < bindings.Length && i < MaxBindings; i++)
        {
            if (_on[i]) Release(bindings[i]);
            if (_macroRunning[i]) StopMacro(i, bindings[i]);
            _on[i] = _toggled[i] = false;
        }
        if (_touchClick) output.MouseButton(_touchButton, false);
        _touchClick = _touching = false;
        _gyroOn = _gyroButtonWas = false;
        _zoneHeld = Buttons.None;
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
            case MapAction.Macro when b.Macro is { } macro:
                // Starts on a press; a toggle or a repeating macro keeps going while it is on.
                if (on && !_on[i] && !_macroRunning[i])
                {
                    _macroRunning[i] = true;
                    _macroStep[i] = 0;
                    _macroNext[i] = timestamp;
                }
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

    // ── Macros ─────────────────────────────────────────────────────────────

    private void RunMacros(Binding[] bindings, ref ControllerState mapped, long timestamp)
    {
        for (var i = 0; i < bindings.Length && i < MaxBindings; i++)
        {
            if (!_macroRunning[i] || bindings[i].Macro is not { } macro) continue;
            var ops = macro.Ops;
            while (_macroRunning[i] && timestamp >= _macroNext[i])
            {
                if (_macroStep[i] >= ops.Length)
                {
                    // The end: let go of what it pressed, then play again only while it is still wanted.
                    var again = _on[i] && (macro.Repeat || bindings[i].Activation == Activation.Toggle);
                    StopMacro(i, bindings[i]);
                    if (again)
                    {
                        _macroRunning[i] = true;
                        _macroStep[i] = 0;
                        _macroNext[i] = timestamp + Stopwatch.Frequency / 1000; // at least a millisecond between rounds
                    }
                    break;
                }
                var step = _macroStep[i]++;
                var op = ops[step];
                switch (op.Kind)
                {
                    case MacroStepKind.KeyDown:
                        output.Key(op.Key, true);
                        _macroDown[i] |= 1UL << step;
                        break;
                    case MacroStepKind.KeyUp:
                        output.Key(op.Key, false);
                        ClearDown(i, ops, MacroStepKind.KeyDown, op);
                        break;
                    case MacroStepKind.MouseDown:
                        output.MouseButton(op.Mouse, true);
                        _macroDown[i] |= 1UL << step;
                        break;
                    case MacroStepKind.MouseUp:
                        output.MouseButton(op.Mouse, false);
                        ClearDown(i, ops, MacroStepKind.MouseDown, op);
                        break;
                    case MacroStepKind.Wheel:
                        output.Wheel(op.Mouse == MouseAction.WheelUp ? 1 : -1);
                        break;
                    case MacroStepKind.PadDown:
                        _macroPad[i] |= op.Pad;
                        break;
                    case MacroStepKind.PadUp:
                        _macroPad[i] &= ~op.Pad;
                        break;
                    case MacroStepKind.Wait:
                        _macroNext[i] = timestamp + (long)op.Ms * Stopwatch.Frequency / 1000;
                        break;
                }
            }
            var pad = _macroPad[i];
            if (pad == Buttons.None) continue;
            mapped.Buttons |= pad;
            if ((pad & Buttons.L2) != 0) mapped.L2 = 255;
            if ((pad & Buttons.R2) != 0) mapped.R2 = 255;
        }
    }

    /// <summary>A key or mouse button let go by the macro itself: its earlier presses are no longer held.</summary>
    private void ClearDown(int i, MacroOp[] ops, MacroStepKind downKind, in MacroOp up)
    {
        var down = _macroDown[i];
        for (var j = 0; down != 0 && j < ops.Length; j++)
        {
            if ((down & (1UL << j)) == 0 || ops[j].Kind != downKind) continue;
            if (downKind == MacroStepKind.KeyDown ? ops[j].Key == up.Key : ops[j].Mouse == up.Mouse) down &= ~(1UL << j);
        }
        _macroDown[i] = down;
    }

    /// <summary>Ends a macro and lets go of every key, mouse button and gamepad button it still holds.</summary>
    private void StopMacro(int i, Binding b)
    {
        var down = _macroDown[i];
        if (down != 0 && b.Macro is { } macro)
        {
            var ops = macro.Ops;
            for (var j = ops.Length - 1; j >= 0; j--)
            {
                if ((down & (1UL << j)) == 0) continue;
                if (ops[j].Kind == MacroStepKind.KeyDown) output.Key(ops[j].Key, false);
                else if (ops[j].Kind == MacroStepKind.MouseDown) output.MouseButton(ops[j].Mouse, false);
            }
        }
        _macroDown[i] = 0;
        _macroPad[i] = Buttons.None;
        _macroRunning[i] = false;
    }

    // ── Touchpad ───────────────────────────────────────────────────────────

    /// <summary>A touchpad click becomes the zone under the finger, kept until the click ends.</summary>
    private Buttons Zones(CompiledProfile p, in ControllerState s, Buttons pressed)
    {
        if ((pressed & Buttons.Touchpad) == 0)
        {
            _zoneHeld = Buttons.None;
            return pressed;
        }
        if (_zoneHeld == Buttons.None)
        {
            var zone = ZoneAt(p.Touch.Layout, s.Touch0.Active ? s.Touch0 : s.Touch1);
            _zoneHeld = (zone & p.ZoneMask) != 0 ? zone : Buttons.Touchpad;
        }
        return (pressed & ~Buttons.Touchpad) | _zoneHeld;
    }

    private static Buttons ZoneAt(TouchZoneLayout layout, in TouchPoint t)
    {
        if (!t.Active) return Buttons.None;
        var right = t.X >= 960;
        var zones = CompiledProfile.ZoneSources;
        if (layout == TouchZoneLayout.Halves) return right ? zones[1].Bit : zones[0].Bit;
        var bottom = t.Y >= 540;
        return (bottom, right) switch
        {
            (false, false) => zones[2].Bit,
            (false, true) => zones[3].Bit,
            (true, false) => zones[4].Bit,
            _ => zones[5].Bit,
        };
    }

    /// <summary>One finger moves the pointer; the click is a left click, with two fingers a right click.</summary>
    private void TouchMouse(CompiledProfile p, in ControllerState s, Buttons effective, ref ControllerState mapped)
    {
        var t = s.Touch0;
        if (t.Active)
        {
            if (_touching && t.Id == _touchId)
            {
                _mouseX += (t.X - _touchX) * p.Touch.Sensitivity;
                _mouseY += (t.Y - _touchY) * p.Touch.Sensitivity;
                MoveMouse();
            }
            _touching = true;
            _touchId = t.Id;
            (_touchX, _touchY) = (t.X, t.Y);
        }
        else _touching = false;

        if (p.TouchpadBound) return; // the click has its own action
        var down = (effective & Buttons.Touchpad) != 0;
        if (down && !_touchClick) _touchButton = s.Touch1.Active ? MouseAction.Right : MouseAction.Left;
        if (down != _touchClick) output.MouseButton(_touchButton, down);
        _touchClick = down;
        mapped.Buttons &= ~Buttons.Touchpad;
    }

    // ── Gyro ───────────────────────────────────────────────────────────────

    /// <summary>Turning left moves left, tilting the far end up moves up (gyro Y is yaw, X is pitch; PROTOCOL.md §3).</summary>
    private void Gyro(CompiledProfile p, in ControllerState s, Buttons pressed, ref ControllerState mapped, double dtMs)
    {
        var g = p.Gyro;
        if (g.Output == GyroOutput.Off) return;
        var held = (pressed & g.Button) != 0;
        if (g.Activation == GyroActivation.Toggle && held && !_gyroButtonWas) _gyroOn = !_gyroOn;
        _gyroButtonWas = held;
        var active = g.Activation switch
        {
            GyroActivation.WhileHeld => held,
            GyroActivation.Toggle => _gyroOn,
            _ => true,
        };
        if (!active) return;

        float yaw = s.Gyro.Y, pitch = s.Gyro.X;
        var speed = MathF.Sqrt(yaw * yaw + pitch * pitch);
        if (speed <= g.DeadZone) return;
        var gain = g.Sensitivity * (1 + g.Acceleration * MathF.Min(speed / 180, 1));
        var x = -yaw * gain;
        var y = -pitch * gain;
        if (g.InvertX) x = -x;
        if (g.InvertY) y = -y;

        if (g.Output == GyroOutput.Mouse)
        {
            _mouseX += (float)(x * dtMs / 1000);
            _mouseY += (float)(y * dtMs / 1000);
            MoveMouse();
            return;
        }
        // On a stick the gyro adds to what the stick already does.
        if (g.Output == GyroOutput.RightStick)
        {
            mapped.RightX = AddToStick(mapped.RightX, x / GyroFullTilt);
            mapped.RightY = AddToStick(mapped.RightY, y / GyroFullTilt);
        }
        else
        {
            mapped.LeftX = AddToStick(mapped.LeftX, x / GyroFullTilt);
            mapped.LeftY = AddToStick(mapped.LeftY, y / GyroFullTilt);
        }
    }

    private static byte AddToStick(byte current, float add) => StickMath.ToByte(Math.Clamp(StickMath.Normalize(current) + add, -1, 1));

    private void MoveMouse()
    {
        var dx = (int)_mouseX;
        var dy = (int)_mouseY;
        if (dx == 0 && dy == 0) return;
        _mouseX -= dx;
        _mouseY -= dy;
        output.Move(dx, dy);
    }

    // ── Sticks ─────────────────────────────────────────────────────────────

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
                MoveMouse();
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
