using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using SenseBridge.App.Localization;
using SenseBridge.App.Theme;
using SenseBridge.Protocol;
using SenseBridge.Triggers;
using TouchPoint = SenseBridge.Protocol.TouchPoint;

namespace SenseBridge.App.Controls;

/// <summary>
/// Live controller drawing (SPEC §8.7). An original schematic, not traced from photos or renders.
/// <list type="bullet">
/// <item>Two layers in a fixed 600 × 360 design space, scaled by a transform: the body (shadow, volume gradient, rim
/// light, wells, idle buttons) is drawn once per body colour; the live layer (presses, sticks, triggers, touch, lights)
/// is redrawn only when the state changed or an animation runs.</item>
/// <item>Presses glow in the accent colour, on in 40 ms and off in 180 ms; sticks leave a 150 ms trail; a touch sends
/// a 300 ms ripple (SPEC §8.6). Raw values are drawn as they are, never smoothed. Reduce motion turns effects off.</item>
/// <item>The lightbar strips show the controller's real colour, the player LEDs its real state, and the trigger scales
/// analog travel with the zone of the current trigger effect.</item>
/// <item>Tilts with the controller (accelerometer, ±6°) through RenderTransform only.</item>
/// <item>On the Mapping page (<see cref="Interactive"/>) controls can be picked with the mouse: hover and selection
/// outlines, and a dot on every control the profile changes.</item>
/// </list>
/// </summary>
public sealed class GamepadView : FrameworkElement
{
    private const double W = 600, H = 360, Fill = 0.92;
    private const double GlowInMs = 40, GlowOutMs = 180, TrailMs = 150, RippleMs = 300, TiltMaxDeg = 6, TiltGain = 0.33, TiltTauMs = 60;

    private enum Btn { Up, Down, Left, Right, Triangle, Circle, Cross, Square, L1, R1, Create, Options, PS, Touchpad, Mute, L3, R3, FnL, FnR, PaddleL, PaddleR, Count }

    private static readonly Buttons[] Flags =
    [
        Buttons.DpadUp, Buttons.DpadDown, Buttons.DpadLeft, Buttons.DpadRight, Buttons.Triangle, Buttons.Circle, Buttons.Cross,
        Buttons.Square, Buttons.L1, Buttons.R1, Buttons.Create, Buttons.Options, Buttons.PS, Buttons.Touchpad, Buttons.Mute,
        Buttons.L3, Buttons.R3, Buttons.FnLeft, Buttons.FnRight, Buttons.PaddleLeft, Buttons.PaddleRight,
    ];

    // ── Geometry (design units) ───────────────────────────────────────────
    private static readonly Geometry Body = Frozen(Geometry.Parse(
        "M 176,72 C 128,72 100,90 86,128 L 48,248 C 34,294 54,338 98,342 C 130,345 150,328 168,304 L 198,264 " +
        "C 208,252 222,247 238,247 L 362,247 C 378,247 392,252 402,264 L 432,304 C 450,328 470,345 502,342 " +
        "C 546,338 566,294 552,248 L 514,128 C 500,90 472,72 424,72 Z"));
    private static readonly Rect PadRect = new(212, 84, 176, 86);
    private static readonly Point DpadCenter = new(140, 150), FaceCenter = new(460, 150);
    private static readonly Point LeftStick = new(222, 206), RightStick = new(378, 206), PsCenter = new(300, 202);
    private const double FaceOffset = 31, FaceRadius = 14.5, StickWell = 33, StickCap = 23, StickTravel = 13;
    private static readonly Rect L2Rect = new(70, 4, 196, 30), R2Rect = new(334, 4, 196, 30);
    private static readonly Point[] Faces =
    [
        new(FaceCenter.X, FaceCenter.Y - FaceOffset), new(FaceCenter.X + FaceOffset, FaceCenter.Y),
        new(FaceCenter.X, FaceCenter.Y + FaceOffset), new(FaceCenter.X - FaceOffset, FaceCenter.Y),
    ];

    private readonly record struct Shape(Geometry Geometry, Point Center, double GlowRadius);

    private static readonly Shape[] Shapes = BuildShapes();
    private static readonly Geometry[] Glyphs = BuildGlyphs();
    private static readonly Geometry DpadWell = BuildDpadWell();

    private static readonly Typeface LabelFace = new(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal,
        FontWeights.SemiBold, FontStretches.Normal);

    // ── State ──────────────────────────────────────────────────────────────
    private readonly DrawingVisual _body = new();
    private readonly DrawingVisual _live = new();
    private readonly VisualCollection _children;
    private readonly RotateTransform _tilt = new();
    private readonly TranslateTransform _tiltShift = new();
    private readonly double[] _glow = new double[(int)Btn.Count];
    private readonly Trail _leftTrail = new(), _rightTrail = new();
    private readonly Ripple[] _ripples = new Ripple[4];
    private readonly Dictionary<string, FormattedText> _labels = new(StringComparer.Ordinal);
    private readonly FormattedText?[] _percent = new FormattedText?[2 * 101];

    // Trigger text is drawn twice, clipped at the fill's edge: L2 filled, L2 empty, R2 filled, R2 empty (reused).
    private readonly RectangleGeometry[] _triggerClips = [new(), new(), new(), new()];

    // Mutable brushes: colour changes reach the screen without rebuilding the drawing.
    private readonly SolidColorBrush _lightbar = new();
    private readonly RadialGradientBrush _lightbarGlow = new() { GradientStops = { new GradientStop(), new GradientStop { Offset = 1 } } };
    private readonly RadialGradientBrush _accentGlow = new() { GradientStops = { new GradientStop(), new GradientStop { Offset = 1 } } };
    private readonly Pen _trailPen;
    private readonly Pen _ripplePen;
    private readonly Pen _selectPen;
    private Pen _hoverPen;
    private SolidColorBrush _accent = new(Color.FromRgb(0x5B, 0x8C, 0xFF));
    private Matrix _fit = Matrix.Identity;
    private string? _selected, _hovered;
    private IReadOnlyCollection<string> _marked = [];

    private Palette _palette = HighContrast.IsOn ? Palette.HighContrast : Palette.Graphite;
    private ControllerState _state;
    private OutputState _output = OutputState.Default;
    private bool _hasState, _isEdge, _touch0Was, _touch1Was;
    private long _lastTick;
    private double _tiltDeg, _tiltY, _dpi = 1;

    public GamepadView()
    {
        _children = new VisualCollection(this) { _body, _live };
        _trailPen = new Pen(_accent, 6) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        _ripplePen = new Pen(_accent, 2);
        _selectPen = new Pen(_accent, 2.5);
        _hoverPen = Frozen(new Pen(_palette.Label, 1.5));
        RenderTransformOrigin = new Point(0.5, 0.5);
        RenderTransform = new TransformGroup { Children = { _tilt, _tiltShift } };
        SnapsToDevicePixels = true;
        Loaded += (_, _) =>
        {
            SyncAccent();
            RenderLive();
        };
        Loc.Changed += () =>
        {
            ClearTextCache();
            RenderLive();
        };
        RenderBody();
        RenderLive();
    }

    /// <summary>"graphite" (default) or "white" (SPEC §8.7).</summary>
    public string BodyColor
    {
        get => ReferenceEquals(_palette, Palette.White) ? "white" : "graphite";
        set
        {
            var p = HighContrast.IsOn ? Palette.HighContrast : value == "white" ? Palette.White : Palette.Graphite;
            if (ReferenceEquals(p, _palette)) return;
            _palette = p;
            _hoverPen = Frozen(new Pen(p.Label, 1.5));
            ClearTextCache();
            RenderBody();
            RenderLive();
        }
    }

    // ── Picking controls (Mapping page) ────────────────────────────────────

    /// <summary>Hovering outlines a control and a click raises <see cref="ControlClicked"/>.</summary>
    public bool Interactive { get; set; }

    /// <summary>The outlined control: a <see cref="Buttons"/> name, or "LeftStick" / "RightStick".</summary>
    public string? SelectedControl
    {
        get => _selected;
        set
        {
            if (_selected == value) return;
            _selected = value;
            RenderLive();
        }
    }

    /// <summary>Controls marked with a dot: the ones the profile changes.</summary>
    public IReadOnlyCollection<string> MarkedControls
    {
        get => _marked;
        set
        {
            _marked = value ?? [];
            RenderLive();
        }
    }

    /// <summary>A control was clicked (same names as <see cref="SelectedControl"/>).</summary>
    public event Action<string>? ControlClicked;

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!Interactive) return;
        var hit = HitControl(e.GetPosition(this));
        if (hit == _hovered) return;
        _hovered = hit;
        Cursor = hit is null ? null : Cursors.Hand;
        RenderLive();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hovered is null) return;
        _hovered = null;
        Cursor = null;
        RenderLive();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (!Interactive || HitControl(e.GetPosition(this)) is not { } hit) return;
        ControlClicked?.Invoke(hit);
        e.Handled = true;
    }

    /// <summary>The control under a point in element coordinates, or null.</summary>
    public string? HitControl(Point point)
    {
        if (!_fit.HasInverse) return null;
        var inverse = _fit;
        inverse.Invert();
        var d = inverse.Transform(point);
        if (L2Rect.Contains(d)) return nameof(Buttons.L2);
        if (R2Rect.Contains(d)) return nameof(Buttons.R2);
        if ((d - LeftStick).Length <= StickWell + 3) return "LeftStick";
        if ((d - RightStick).Length <= StickWell + 3) return "RightStick";

        string? nearest = null;
        var best = 16.0;
        for (var i = 0; i < (int)Btn.Count; i++)
        {
            var b = (Btn)i;
            if (b is Btn.L3 or Btn.R3 or Btn.Touchpad) continue;
            if (b is Btn.FnL or Btn.FnR or Btn.PaddleL or Btn.PaddleR && !_isEdge) continue;
            var shape = Shapes[i];
            if (shape.Geometry.FillContains(d)) return Flags[i].ToString();
            // Small buttons get a little slack around them.
            var bounds = shape.Geometry.Bounds;
            var distance = Math.Max(0, (d - shape.Center).Length - Math.Min(bounds.Width, bounds.Height) / 2);
            if (distance < best)
            {
                best = distance;
                nearest = Flags[i].ToString();
            }
        }
        if (nearest is not null) return nearest;
        return PadRect.Contains(d) ? nameof(Buttons.Touchpad) : null;
    }

    /// <summary>The outline box of a control in design units.</summary>
    private static Rect? BoundsOf(string name)
    {
        switch (name)
        {
            case nameof(Buttons.L2): return L2Rect;
            case nameof(Buttons.R2): return R2Rect;
            case "LeftStick": return new Rect(LeftStick.X - StickWell, LeftStick.Y - StickWell, StickWell * 2, StickWell * 2);
            case "RightStick": return new Rect(RightStick.X - StickWell, RightStick.Y - StickWell, StickWell * 2, StickWell * 2);
        }
        if (!Enum.TryParse<Buttons>(name, out var flag)) return null;
        var i = Array.IndexOf(Flags, flag);
        return i < 0 ? null : Shapes[i].Geometry.Bounds;
    }

    private static void Outline(DrawingContext dc, string name, Pen pen)
    {
        if (BoundsOf(name) is not { } r) return;
        r.Inflate(4, 4);
        var radius = Math.Min(Math.Min(r.Width, r.Height) / 2, name is nameof(Buttons.L2) or nameof(Buttons.R2) ? 13 : 99);
        dc.DrawRoundedRectangle(null, pen, r, radius, radius);
    }

    private void Mark(DrawingContext dc, string name)
    {
        if (BoundsOf(name) is not { } r) return;
        var c = name is "LeftStick" or "RightStick"
            ? new Point(r.X + r.Width * 0.85, r.Y + r.Height * 0.15)
            : new Point(r.Right + 1, r.Top - 1);
        dc.DrawEllipse(_accent, _palette.WellRim, c, 3.6, 3.6);
    }

    /// <summary>Instant presses, no trails, ripples or tilt (SPEC §8.6).</summary>
    public bool ReduceMotion { get; set; }

    /// <summary>Tilt the drawing with the controller (SPEC §8.7).</summary>
    public bool GyroTilt { get; set; } = true;

    /// <summary>True while a fade, trail, ripple or tilt still moves: keep calling <see cref="Update"/> each frame.</summary>
    public bool IsAnimating { get; private set; }

    /// <summary>No controller: idle drawing, lights off.</summary>
    public void Clear()
    {
        _hasState = false;
        _output = OutputState.Default;
        _output.LightbarB = 0;
        _output.PlayerLeds = 0;
        Array.Clear(_glow);
        _tiltDeg = _tiltY = 0;
        _tilt.Angle = _tiltShift.Y = 0;
        IsAnimating = false;
        RenderLive();
    }

    public void Update(in ControllerState state, in OutputState output, bool isEdge)
    {
        var now = Stopwatch.GetTimestamp();
        var dtMs = _lastTick == 0 ? 16 : Math.Min(100, (now - _lastTick) * 1000.0 / Stopwatch.Frequency);
        _lastTick = now;
        _state = state;
        _output = output;
        _isEdge = isEdge;
        _hasState = true;

        var animating = false;
        for (var i = 0; i < (int)Btn.Count; i++)
        {
            var target = (state.Buttons & Flags[i]) != 0 ? 1.0 : 0.0;
            if (ReduceMotion) _glow[i] = target;
            else if (_glow[i] < target) _glow[i] = Math.Min(target, _glow[i] + dtMs / GlowInMs);
            else if (_glow[i] > target) _glow[i] = Math.Max(target, _glow[i] - dtMs / GlowOutMs);
            animating |= _glow[i] != target;
        }

        if (!ReduceMotion)
        {
            animating |= _leftTrail.Add(StickPoint(LeftStick, state.LeftX, state.LeftY), now);
            animating |= _rightTrail.Add(StickPoint(RightStick, state.RightX, state.RightY), now);
            if (state.Touch0.Active && !_touch0Was) StartRipple(PadPoint(state.Touch0), now);
            if (state.Touch1.Active && !_touch1Was) StartRipple(PadPoint(state.Touch1), now);
            foreach (var r in _ripples) animating |= r.Start != 0 && Ms(now - r.Start) < RippleMs;
        }
        _touch0Was = state.Touch0.Active;
        _touch1Was = state.Touch1.Active;
        animating |= UpdateTilt(state, dtMs);
        IsAnimating = animating;

        SyncAccent();
        RenderLive();
    }

    // ── Layout: both layers live in design space; one transform fits them ─
    protected override int VisualChildrenCount => _children.Count;

    protected override Visual GetVisualChild(int index) => _children[index];

    protected override Size MeasureOverride(Size availableSize)
    {
        var w = double.IsInfinity(availableSize.Width) ? W : availableSize.Width;
        var h = w * H / W;
        if (!double.IsInfinity(availableSize.Height) && h > availableSize.Height)
        {
            h = availableSize.Height;
            w = h * W / H;
        }
        return new Size(w, h);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        // Leave room so the ±6° tilt stays inside the box.
        var k = Math.Min(finalSize.Width / W, finalSize.Height / H) * Fill;
        var fit = new MatrixTransform(k, 0, 0, k, (finalSize.Width - W * k) / 2, (finalSize.Height - H * k) / 2);
        fit.Freeze();
        _fit = fit.Matrix;
        _body.Transform = fit;
        _live.Transform = fit;
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (dpi != _dpi)
        {
            _dpi = dpi;
            ClearTextCache();
            RenderLive();
        }
        return finalSize;
    }

    // ── Body layer ─────────────────────────────────────────────────────────
    private void RenderBody()
    {
        var p = _palette;
        using var dc = _body.RenderOpen();
        dc.DrawEllipse(p.Shadow, null, new Point(300, 340), 262, 26);
        dc.DrawGeometry(p.BodyFill, null, Body);
        dc.DrawGeometry(p.Sheen, null, Body);
        dc.DrawGeometry(null, p.RimPen, Body);

        dc.DrawRoundedRectangle(p.Track, p.TrackPen, L2Rect, 10, 10);
        dc.DrawRoundedRectangle(p.Track, p.TrackPen, R2Rect, 10, 10);
        dc.DrawRoundedRectangle(p.PadFill, p.PadRim, PadRect, 14, 14);

        dc.DrawGeometry(p.Well, p.WellRim, DpadWell);
        foreach (var c in Faces) dc.DrawEllipse(p.Well, p.WellRim, c, FaceRadius + 4, FaceRadius + 4);
        dc.DrawEllipse(p.Well, p.WellRim, LeftStick, StickWell, StickWell);
        dc.DrawEllipse(p.Well, p.WellRim, RightStick, StickWell, StickWell);
        dc.DrawEllipse(p.Well, p.WellRim, PsCenter, 14, 14);

        for (var i = 0; i < (int)Btn.Count; i++)
        {
            var b = (Btn)i;
            if (b is Btn.Touchpad or Btn.L3 or Btn.R3) continue;
            if (b is Btn.FnL or Btn.FnR or Btn.PaddleL or Btn.PaddleR) continue; // Edge only, drawn live
            dc.DrawGeometry(p.Button, p.ButtonRim, Shapes[i].Geometry);
        }
        for (var i = 0; i < 4; i++) dc.DrawGeometry(null, p.Glyph, Glyphs[i]);
    }

    // ── Live layer ─────────────────────────────────────────────────────────
    private void RenderLive()
    {
        var p = _palette;
        var s = _state;
        var o = _output;
        var now = Stopwatch.GetTimestamp();
        using var dc = _live.RenderOpen();

        Trigger(dc, L2Rect, _hasState ? s.L2 : (byte)0, o.LeftTrigger, "L2", 0);
        Trigger(dc, R2Rect, _hasState ? s.R2 : (byte)0, o.RightTrigger, "R2", 2);

        // Lightbar strips beside the touchpad in the controller's real colour, then the five player LEDs.
        var lit = o.LightbarR > 6 || o.LightbarG > 6 || o.LightbarB > 6;
        var left = new Rect(PadRect.X - 9, PadRect.Y + 12, 4, PadRect.Height - 24);
        var right = new Rect(PadRect.Right + 5, PadRect.Y + 12, 4, PadRect.Height - 24);
        if (lit)
        {
            var c = Color.FromRgb(o.LightbarR, o.LightbarG, o.LightbarB);
            _lightbar.Color = c;
            _lightbarGlow.GradientStops[0].Color = Color.FromArgb(0x80, c.R, c.G, c.B);
            _lightbarGlow.GradientStops[1].Color = Color.FromArgb(0, c.R, c.G, c.B);
            dc.DrawEllipse(_lightbarGlow, null, new Point(left.X + 2, left.Y + left.Height / 2), 18, left.Height / 2 + 16);
            dc.DrawEllipse(_lightbarGlow, null, new Point(right.X + 2, right.Y + right.Height / 2), 18, right.Height / 2 + 16);
            dc.DrawRoundedRectangle(_lightbar, null, left, 2, 2);
            dc.DrawRoundedRectangle(_lightbar, null, right, 2, 2);
        }
        else
        {
            dc.DrawRoundedRectangle(p.LedOff, null, left, 2, 2);
            dc.DrawRoundedRectangle(p.LedOff, null, right, 2, 2);
        }
        for (var i = 0; i < 5; i++)
        {
            var on = (o.PlayerLeds & (1 << i)) != 0;
            var c = new Point(300 - 20 + i * 10, 181);
            if (on) dc.DrawEllipse(p.LedGlow, null, c, 7, 7);
            dc.DrawEllipse(on ? p.LedOn : p.LedOff, null, c, 2.4, 2.4);
        }

        // Touchpad: press tint, contacts, ripples.
        Press(dc, Btn.Touchpad, glow: false);
        if (_hasState)
        {
            Contact(dc, s.Touch0);
            Contact(dc, s.Touch1);
        }
        foreach (var r in _ripples)
        {
            if (r.Start == 0) continue;
            var t = Ms(now - r.Start) / RippleMs;
            if (t >= 1) continue;
            dc.PushOpacity(0.75 * (1 - t));
            dc.DrawEllipse(null, _ripplePen, r.Center, 6 + 24 * t, 6 + 24 * t);
            dc.Pop();
        }

        for (var i = 0; i < (int)Btn.Count; i++)
        {
            var b = (Btn)i;
            if (b is Btn.Touchpad or Btn.L3 or Btn.R3) continue;
            if (b is Btn.FnL or Btn.FnR or Btn.PaddleL or Btn.PaddleR)
            {
                if (!_isEdge) continue;
                dc.DrawGeometry(p.Button, p.ButtonRim, Shapes[i].Geometry);
            }
            Press(dc, b, glow: true);
        }

        // Face glyphs turn dark on the accent fill.
        for (var i = 0; i < 4; i++)
        {
            var g = _glow[(int)Btn.Triangle + i];
            if (g <= 0.5) continue;
            dc.DrawGeometry(null, p.GlyphOnAccent, Glyphs[i]);
        }

        Stick(dc, LeftStick, _hasState ? s.LeftX : (byte)128, _hasState ? s.LeftY : (byte)128, Btn.L3, _leftTrail, now);
        Stick(dc, RightStick, _hasState ? s.RightX : (byte)128, _hasState ? s.RightY : (byte)128, Btn.R3, _rightTrail, now);

        if (o.MuteLed != MuteLed.Off)
        {
            dc.PushOpacity(o.MuteLed == MuteLed.On ? 1 : 0.6);
            dc.DrawGeometry(p.MuteOn, null, Shapes[(int)Btn.Mute].Geometry);
            dc.Pop();
        }

        if (Interactive)
        {
            foreach (var name in _marked) Mark(dc, name);
            if (_hovered is not null && _hovered != _selected) Outline(dc, _hovered, _hoverPen);
            if (_selected is not null) Outline(dc, _selected, _selectPen);
        }
    }

    private void Trigger(DrawingContext dc, Rect r, byte value, in TriggerEffect effect, string label, int clip)
    {
        var p = _palette;
        var inner = new Rect(r.X + 3, r.Y + 3, r.Width - 6, r.Height - 6);
        if (TriggerEffects.TryGetZone(effect, out var from, out var to, out var name))
        {
            var zone = new Rect(inner.X + inner.Width * from, inner.Y, Math.Max(4, inner.Width * (to - from)), inner.Height);
            dc.DrawRoundedRectangle(p.Zone, p.ZonePen, zone, 7, 7);
            label = label + " · " + Loc.T("Zone." + name);
        }
        if (value > 0)
        {
            var fill = new Rect(inner.X, inner.Y, Math.Max(inner.Height, inner.Width * value / 255.0), inner.Height);
            dc.DrawRoundedRectangle(_accent, null, fill, 7, 7);
        }
        // The text is dark over the accent fill and light beside it, split exactly at the fill's edge: a letter the
        // edge passes through shows in both colours, so no part of it sinks into a surface of its own colour.
        var filled = value > 0 ? Math.Max(inner.Height, inner.Width * value / 255.0) : 0;
        var percent = (int)Math.Round(value * 100 / 255.0);
        var split = Math.Min(inner.X + filled, inner.Right);
        if (filled > 0)
        {
            _triggerClips[clip].Rect = new Rect(inner.X, inner.Y, split - inner.X, inner.Height);
            dc.PushClip(_triggerClips[clip]);
            TriggerText(dc, inner, Label(label, true), Percent(percent, true));
            dc.Pop();
        }
        if (split < inner.Right)
        {
            _triggerClips[clip + 1].Rect = new Rect(split, inner.Y, inner.Right - split, inner.Height);
            dc.PushClip(_triggerClips[clip + 1]);
            TriggerText(dc, inner, Label(label, false), Percent(percent, false));
            dc.Pop();
        }
    }

    private static void TriggerText(DrawingContext dc, Rect inner, FormattedText text, FormattedText pct)
    {
        dc.DrawText(text, new Point(inner.X + 10, inner.Y + (inner.Height - text.Height) / 2));
        dc.DrawText(pct, new Point(inner.Right - 10 - pct.Width, inner.Y + (inner.Height - pct.Height) / 2));
    }

    /// <summary>Accent fill with a soft glow at the button's current intensity.</summary>
    private void Press(DrawingContext dc, Btn b, bool glow)
    {
        var g = _glow[(int)b];
        if (g <= 0) return;
        var shape = Shapes[(int)b];
        dc.PushOpacity(g);
        if (glow) dc.DrawEllipse(_accentGlow, null, shape.Center, shape.GlowRadius, shape.GlowRadius);
        if (b == Btn.Touchpad) dc.PushOpacity(0.35);
        dc.DrawGeometry(_accent, null, shape.Geometry);
        if (b == Btn.Touchpad) dc.Pop();
        dc.Pop();
    }

    private void Contact(DrawingContext dc, in TouchPoint t)
    {
        if (!t.Active) return;
        var c = PadPoint(t);
        dc.DrawEllipse(_accentGlow, null, c, 15, 15);
        dc.DrawEllipse(_accent, null, c, 4.5, 4.5);
    }

    private void Stick(DrawingContext dc, Point center, byte x, byte y, Btn click, Trail trail, long now)
    {
        var p = _palette;
        var cap = StickPoint(center, x, y);
        if (!ReduceMotion) trail.Draw(dc, _trailPen, now);
        var g = _glow[(int)click];
        if (g > 0)
        {
            dc.PushOpacity(g);
            dc.DrawEllipse(_accentGlow, null, cap, StickCap * 1.9, StickCap * 1.9);
            dc.Pop();
        }
        dc.DrawEllipse(p.StickCap, p.ButtonRim, cap, StickCap, StickCap);
        dc.DrawEllipse(p.StickTop, null, cap, StickCap - 6, StickCap - 6);
        if (g > 0)
        {
            dc.PushOpacity(g * 0.85);
            dc.DrawEllipse(_accent, null, cap, StickCap, StickCap);
            dc.Pop();
        }
        dc.DrawEllipse(_accent, null, cap, 3.5, 3.5);
    }

    /// <summary>Picks up the (animated) accent brush from the window so the drawing follows the dynamic accent.</summary>
    private void SyncAccent()
    {
        if (TryFindResource("Brush.Accent") is SolidColorBrush accent && !ReferenceEquals(accent, _accent))
        {
            _accent = accent;
            _trailPen.Brush = accent;
            _ripplePen.Brush = accent;
            _selectPen.Brush = accent;
        }
        var c = _accent.Color;
        if (_accentGlow.GradientStops[0].Color.R == c.R && _accentGlow.GradientStops[0].Color.G == c.G &&
            _accentGlow.GradientStops[0].Color.B == c.B && _accentGlow.GradientStops[0].Color.A != 0) return;
        _accentGlow.GradientStops[0].Color = Color.FromArgb(0x90, c.R, c.G, c.B);
        _accentGlow.GradientStops[1].Color = Color.FromArgb(0, c.R, c.G, c.B);
    }

    private bool UpdateTilt(in ControllerState s, double dtMs)
    {
        if (!GyroTilt || ReduceMotion)
        {
            _tiltDeg = _tiltY = 0;
            _tilt.Angle = _tiltShift.Y = 0;
            return false;
        }
        // Gravity from the accelerometer: roll tilts the drawing, pitch nudges it. Presentation only.
        var up = Math.Max(0.25, Math.Abs(s.Accel.Y));
        // A third of the real angle: a held controller rolls ±20°, the drawing answers with a gentle ±6° at most.
        var targetDeg = Math.Clamp(-Math.Atan2(s.Accel.X, up) * 180 / Math.PI * TiltGain, -TiltMaxDeg, TiltMaxDeg);
        var targetY = Math.Clamp(Math.Atan2(s.Accel.Z, up) * 180 / Math.PI * TiltGain, -TiltMaxDeg, TiltMaxDeg) * 0.8;
        var a = 1 - Math.Exp(-dtMs / TiltTauMs);
        _tiltDeg += (targetDeg - _tiltDeg) * a;
        _tiltY += (targetY - _tiltY) * a;
        _tilt.Angle = Math.Round(_tiltDeg, 2);
        _tiltShift.Y = Math.Round(_tiltY, 2);
        return Math.Abs(targetDeg - _tiltDeg) > 0.05 || Math.Abs(targetY - _tiltY) > 0.05;
    }

    private void StartRipple(Point c, long now)
    {
        var oldest = 0;
        for (var i = 1; i < _ripples.Length; i++)
            if (_ripples[i].Start < _ripples[oldest].Start) oldest = i;
        _ripples[oldest] = new Ripple(c, now);
    }

    // ── Text (cached; trigger labels change at most once per effect) ──────
    private FormattedText Label(string text, bool onAccent)
    {
        var key = onAccent ? "1" + text : "0" + text;
        if (!_labels.TryGetValue(key, out var t))
        {
            if (_labels.Count > 64) _labels.Clear();
            t = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, LabelFace, 12,
                onAccent ? _palette.OnAccentText : _palette.Label, _dpi);
            _labels[key] = t;
        }
        return t;
    }

    private FormattedText Percent(int value, bool onAccent)
    {
        ref var t = ref _percent[(onAccent ? 101 : 0) + Math.Clamp(value, 0, 100)];
        t ??= new FormattedText(value.ToString(CultureInfo.InvariantCulture) + " %", CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight, LabelFace, 12, onAccent ? _palette.OnAccentText : _palette.Label, _dpi);
        return t;
    }

    private void ClearTextCache()
    {
        _labels.Clear();
        Array.Clear(_percent);
    }

    // ── Helpers ────────────────────────────────────────────────────────────
    private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    private static Point StickPoint(Point center, byte x, byte y) =>
        new(center.X + (x - 127.5) / 127.5 * StickTravel, center.Y + (y - 127.5) / 127.5 * StickTravel);

    /// <summary>Touch coordinates (1920 × 1080 space, PROTOCOL.md §3.5) to the drawn pad.</summary>
    private static Point PadPoint(in TouchPoint t) =>
        new(PadRect.X + 8 + Math.Clamp(t.X / 1919.0, 0, 1) * (PadRect.Width - 16),
            PadRect.Y + 8 + Math.Clamp(t.Y / 1079.0, 0, 1) * (PadRect.Height - 16));

    private static Shape[] BuildShapes()
    {
        static Shape Rounded(double x, double y, double w, double h, double r, double glow) =>
            new(Frozen(new RectangleGeometry(new Rect(x, y, w, h), r, r)), new Point(x + w / 2, y + h / 2), glow);
        static Shape Round(Point c, double r, double glow) => new(Frozen(new EllipseGeometry(c, r, r)), c, glow);

        var d = DpadCenter;
        var shapes = new Shape[(int)Btn.Count];
        shapes[(int)Btn.Up] = Rounded(d.X - 12, d.Y - 42, 24, 29, 6, 30);
        shapes[(int)Btn.Down] = Rounded(d.X - 12, d.Y + 13, 24, 29, 6, 30);
        shapes[(int)Btn.Left] = Rounded(d.X - 42, d.Y - 12, 29, 24, 6, 30);
        shapes[(int)Btn.Right] = Rounded(d.X + 13, d.Y - 12, 29, 24, 6, 30);
        shapes[(int)Btn.Triangle] = Round(Faces[0], FaceRadius, 32);
        shapes[(int)Btn.Circle] = Round(Faces[1], FaceRadius, 32);
        shapes[(int)Btn.Cross] = Round(Faces[2], FaceRadius, 32);
        shapes[(int)Btn.Square] = Round(Faces[3], FaceRadius, 32);
        shapes[(int)Btn.L1] = Rounded(98, 42, 136, 13, 6.5, 60);
        shapes[(int)Btn.R1] = Rounded(366, 42, 136, 13, 6.5, 60);
        shapes[(int)Btn.Create] = Rounded(186, 90, 9, 24, 4.5, 20);
        shapes[(int)Btn.Options] = Rounded(405, 90, 9, 24, 4.5, 20);
        shapes[(int)Btn.PS] = Round(PsCenter, 10.5, 26);
        shapes[(int)Btn.Touchpad] = Rounded(PadRect.X, PadRect.Y, PadRect.Width, PadRect.Height, 14, 0);
        shapes[(int)Btn.Mute] = Rounded(286, 226, 28, 8, 4, 22);
        shapes[(int)Btn.L3] = Round(LeftStick, StickCap, 44);
        shapes[(int)Btn.R3] = Round(RightStick, StickCap, 44);
        shapes[(int)Btn.FnL] = Rounded(178, 256, 26, 9, 4.5, 22);
        shapes[(int)Btn.FnR] = Rounded(396, 256, 26, 9, 4.5, 22);
        shapes[(int)Btn.PaddleL] = Rounded(72, 300, 44, 11, 5.5, 34);
        shapes[(int)Btn.PaddleR] = Rounded(484, 300, 44, 11, 5.5, 34);
        return shapes;
    }

    private static Geometry[] BuildGlyphs()
    {
        Point t = Faces[0], c = Faces[1], x = Faces[2], q = Faces[3];
        var tri = Frozen(Geometry.Parse(string.Create(CultureInfo.InvariantCulture,
            $"M {t.X},{t.Y - 6} L {t.X + 6},{t.Y + 4.5} L {t.X - 6},{t.Y + 4.5} Z")));
        var circle = Frozen(new EllipseGeometry(c, 5.5, 5.5));
        var cross = new GeometryGroup
        {
            Children =
            {
                new LineGeometry(new Point(x.X - 5, x.Y - 5), new Point(x.X + 5, x.Y + 5)),
                new LineGeometry(new Point(x.X + 5, x.Y - 5), new Point(x.X - 5, x.Y + 5)),
            },
        };
        var square = Frozen(new RectangleGeometry(new Rect(q.X - 5, q.Y - 5, 10, 10)));
        return [tri, circle, Frozen(cross), square];
    }

    private static CombinedGeometry BuildDpadWell()
    {
        var d = DpadCenter;
        var g = new GeometryGroup { FillRule = FillRule.Nonzero };
        g.Children.Add(new RectangleGeometry(new Rect(d.X - 16, d.Y - 46, 32, 92), 10, 10));
        g.Children.Add(new RectangleGeometry(new Rect(d.X - 46, d.Y - 16, 92, 32), 10, 10));
        return Frozen(new CombinedGeometry(GeometryCombineMode.Union, g.Children[0], g.Children[1]));
    }

    private static T Frozen<T>(T f) where T : Freezable
    {
        f.Freeze();
        return f;
    }

    private readonly record struct Ripple(Point Center, long Start);

    /// <summary>Last stick positions with timestamps, drawn as a fading tail.</summary>
    private sealed class Trail
    {
        private readonly Point[] _points = new Point[16];
        private readonly long[] _times = new long[16];
        private int _count, _head;

        /// <summary>Adds a sample; returns true while the tail is still visible.</summary>
        public bool Add(Point p, long now)
        {
            var last = (_head + _points.Length - 1) % _points.Length;
            if (_count == 0 || (p - _points[last]).Length > 0.6)
            {
                _points[_head] = p;
                _times[_head] = now;
                _head = (_head + 1) % _points.Length;
                _count = Math.Min(_count + 1, _points.Length);
            }
            else
            {
                _times[last] = now; // resting: keep the newest point fresh so the tail fades behind it
            }
            for (var i = 1; i < _count; i++)
            {
                var idx = (_head + _points.Length - 1 - i) % _points.Length;
                if (Ms(now - _times[idx]) < TrailMs) return true;
            }
            return false;
        }

        public void Draw(DrawingContext dc, Pen pen, long now)
        {
            for (var i = 1; i < _count; i++)
            {
                var b = (_head + _points.Length - i) % _points.Length;
                var a = (b + _points.Length - 1) % _points.Length;
                var age = Ms(now - _times[a]);
                if (age >= TrailMs) continue;
                dc.PushOpacity(0.4 * (1 - age / TrailMs));
                dc.DrawLine(pen, _points[a], _points[b]);
                dc.Pop();
            }
        }
    }

    /// <summary>Frozen brushes for one body colour.</summary>
    private sealed class Palette
    {
        public required Brush Shadow { get; init; }
        public required Brush BodyFill { get; init; }
        public required Brush Sheen { get; init; }
        public required Pen RimPen { get; init; }
        public required Brush Track { get; init; }
        public required Pen TrackPen { get; init; }
        public required Brush PadFill { get; init; }
        public required Pen PadRim { get; init; }
        public required Brush Well { get; init; }
        public required Pen WellRim { get; init; }
        public required Brush Button { get; init; }
        public required Pen ButtonRim { get; init; }
        public required Brush StickCap { get; init; }
        public required Brush StickTop { get; init; }
        public required Pen Glyph { get; init; }
        public required Pen GlyphOnAccent { get; init; }
        public required Brush Zone { get; init; }
        public required Pen ZonePen { get; init; }
        public required Brush LedOn { get; init; }
        public required Brush LedOff { get; init; }
        public required Brush LedGlow { get; init; }
        public required Brush MuteOn { get; init; }
        public required Brush Label { get; init; }
        public required Brush OnAccentText { get; init; }

        public static Palette Graphite { get; } = Make(new Colors
        {
            BodyTop = "#313744",
            BodyBottom = "#191D25",
            Rim = "#2EFFFFFF",
            Track = "#12151C",
            TrackRim = "#1AFFFFFF",
            PadTop = "#262B36",
            PadBottom = "#1C2029",
            PadRim = "#1AFFFFFF",
            Well = "#0F1217",
            WellRim = "#0DFFFFFF",
            ButtonTop = "#3A4150",
            ButtonBottom = "#2A303C",
            ButtonRim = "#24FFFFFF",
            Glyph = "#C2C8D3",
            Label = "#A9B0C0",
            Shadow = "#A6000000",
            LedOff = "#3A404C",
        });

        public static Palette White { get; } = Make(new Colors
        {
            BodyTop = "#F4F6FA",
            BodyBottom = "#CDD3DD",
            Rim = "#CCFFFFFF",
            Track = "#12151C",
            TrackRim = "#1AFFFFFF",
            PadTop = "#E9ECF2",
            PadBottom = "#D6DBE4",
            PadRim = "#33000000",
            Well = "#BBC2CE",
            WellRim = "#26000000",
            ButtonTop = "#FDFDFE",
            ButtonBottom = "#E2E6ED",
            ButtonRim = "#33000000",
            Glyph = "#596173",
            Label = "#A9B0C0",
            Shadow = "#B3000000",
            LedOff = "#9AA2B0",
        });

        /// <summary>A line drawing in the system's high-contrast colours (SPEC §8.9): no fills, glows or shadows.</summary>
        public static Palette HighContrast { get; } = MakeHighContrast();

        private static Palette MakeHighContrast()
        {
            static Brush S(Color c) => Frozen(new SolidColorBrush(c));
            var window = S(SystemColors.WindowColor);
            var text = S(SystemColors.WindowTextColor);
            var highlight = S(SystemColors.HighlightColor);
            var onHighlight = S(SystemColors.HighlightTextColor);
            var line = Frozen(new Pen(text, 1));
            return new Palette
            {
                Shadow = Brushes.Transparent,
                BodyFill = window,
                Sheen = Brushes.Transparent,
                RimPen = Frozen(new Pen(text, 1.5)),
                Track = window,
                TrackPen = line,
                PadFill = window,
                PadRim = line,
                Well = window,
                WellRim = line,
                Button = window,
                ButtonRim = line,
                StickCap = window,
                StickTop = window,
                Glyph = Frozen(new Pen(text, 1.6)),
                GlyphOnAccent = Frozen(new Pen(onHighlight, 1.9)),
                Zone = window,
                ZonePen = Frozen(new Pen(highlight, 1.5)),
                LedOn = highlight,
                LedOff = S(SystemColors.GrayTextColor),
                LedGlow = Brushes.Transparent,
                MuteOn = highlight,
                Label = text,
                OnAccentText = onHighlight,
            };
        }

        private sealed class Colors
        {
            public required string BodyTop, BodyBottom, Rim, Track, TrackRim, PadTop, PadBottom, PadRim, Well, WellRim;
            public required string ButtonTop, ButtonBottom, ButtonRim, Glyph, Label, Shadow, LedOff;
        }

        private static Palette Make(Colors c)
        {
            static Color C(string hex) => (Color)ColorConverter.ConvertFromString(hex);
            static Brush Solid(string hex) => Frozen(new SolidColorBrush(C(hex)));
            static Brush Vertical(string top, string bottom) => Frozen(new LinearGradientBrush(C(top), C(bottom), 90));
            static Pen P(Brush b, double w) => Frozen(new Pen(b, w));

            // Rim light: bright along the top edge, gone by the middle (SPEC §8.7: a 1 px rim light).
            var rim = Frozen(new LinearGradientBrush(new GradientStopCollection
            {
                new(C(c.Rim), 0), new(Color.FromArgb(0, 255, 255, 255), 0.45),
            }, 90));
            // Soft volume: a wide highlight over the upper body.
            var sheen = Frozen(new RadialGradientBrush(new GradientStopCollection
            {
                new(Color.FromArgb(0x1C, 255, 255, 255), 0), new(Color.FromArgb(0, 255, 255, 255), 1),
            })
            { Center = new Point(0.5, 0.15), GradientOrigin = new Point(0.5, 0.05), RadiusX = 0.6, RadiusY = 0.55 });
            return new Palette
            {
                Shadow = Frozen(new RadialGradientBrush(C(c.Shadow), Color.FromArgb(0, 0, 0, 0))),
                BodyFill = Vertical(c.BodyTop, c.BodyBottom),
                Sheen = sheen,
                RimPen = P(rim, 1.5),
                Track = Solid(c.Track),
                TrackPen = P(Solid(c.TrackRim), 1),
                PadFill = Vertical(c.PadTop, c.PadBottom),
                PadRim = P(Solid(c.PadRim), 1),
                Well = Solid(c.Well),
                WellRim = P(Solid(c.WellRim), 1),
                Button = Vertical(c.ButtonTop, c.ButtonBottom),
                ButtonRim = P(Solid(c.ButtonRim), 1),
                StickCap = Vertical(c.ButtonTop, c.ButtonBottom),
                StickTop = Vertical(c.ButtonBottom, c.ButtonTop),
                Glyph = P(Solid(c.Glyph), 1.6),
                GlyphOnAccent = P(Solid("#0B0D12"), 1.9),
                Zone = Solid("#59A66BFF"),
                ZonePen = P(Solid("#B3A66BFF"), 1),
                LedOn = Solid("#F2F4F8"),
                LedOff = Solid(c.LedOff),
                LedGlow = Frozen(new RadialGradientBrush(Color.FromArgb(0x73, 0xF2, 0xF4, 0xF8), Color.FromArgb(0, 0xF2, 0xF4, 0xF8))),
                MuteOn = Solid("#FFB547"),
                Label = Solid(c.Label),
                OnAccentText = Solid("#0B0D12"),
            };
        }
    }
}
