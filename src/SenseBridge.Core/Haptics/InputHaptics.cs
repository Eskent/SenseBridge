using System.Runtime.Versioning;
using SenseBridge.Protocol;

namespace SenseBridge.Haptics;

/// <summary>
/// Haptics from the controller itself (SPEC §10.4): a click when a button goes down, ticks as a trigger travels like a
/// ratchet, a bump when a stick reaches its edge. Each plays on the side of the control. Fed every input report on the
/// read thread; allocates nothing and never blocks (the player's lock is held for microseconds).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class InputHaptics
{
    private const Buttons LeftSide = Buttons.DpadUp | Buttons.DpadDown | Buttons.DpadLeft | Buttons.DpadRight | Buttons.L1 |
                                     Buttons.L3 | Buttons.Create | Buttons.FnLeft | Buttons.PaddleLeft;
    private const Buttons RightSide = Buttons.Cross | Buttons.Circle | Buttons.Square | Buttons.Triangle | Buttons.R1 |
                                      Buttons.R3 | Buttons.Options | Buttons.FnRight | Buttons.PaddleRight;
    private const Buttons Middle = Buttons.PS | Buttons.Touchpad | Buttons.Mute;

    private volatile HapticsPlayer? _player;
    private volatile HapticsSettings _settings = new();
    private Buttons _before;
    private int _l2Zone, _r2Zone;
    private bool _leftEdge, _rightEdge;

    /// <summary>The controller's player while one is open (the host sets and clears it).</summary>
    public HapticsPlayer? Player
    {
        get => _player;
        set => _player = value;
    }

    public HapticsSettings Settings
    {
        get => _settings;
        set => _settings = value ?? new HapticsSettings();
    }

    /// <summary>Anything to play at all: the host keeps the controller's sound device open for it.</summary>
    public static bool Wanted(HapticsSettings s) => s.ButtonClicks > 0 || s.TriggerTicks > 0 || s.StickBumps > 0;

    public void OnInput(in ControllerState state)
    {
        var p = _player;
        var s = _settings;
        var pressed = state.Buttons & ~_before;
        _before = state.Buttons;
        var l2 = state.L2 * 10 / 256;
        var r2 = state.R2 * 10 / 256;
        var leftEdge = Edge(state.LeftX, state.LeftY, _leftEdge);
        var rightEdge = Edge(state.RightX, state.RightY, _rightEdge);
        var (l2Up, r2Up) = (l2 > _l2Zone, r2 > _r2Zone);
        var (leftBump, rightBump) = (leftEdge && !_leftEdge, rightEdge && !_rightEdge);
        (_l2Zone, _r2Zone, _leftEdge, _rightEdge) = (l2, r2, leftEdge, rightEdge);
        if (p is null) return;

        var click = (float)Math.Clamp(s.ButtonClicks, 0, 1);
        if (click > 0 && pressed != Buttons.None)
        {
            var left = (pressed & LeftSide) != 0 || (pressed & Middle) != 0;
            var right = (pressed & RightSide) != 0 || (pressed & Middle) != 0;
            p.Pulse(left ? click : 0, right ? click : 0, 190, 14);
        }
        var tick = (float)Math.Clamp(s.TriggerTicks, 0, 1) * 0.6f;
        if (tick > 0)
        {
            if (l2Up) p.Pulse(tick, 0, 150, 9);
            if (r2Up) p.Pulse(0, tick, 150, 9);
        }
        var bump = (float)Math.Clamp(s.StickBumps, 0, 1) * 0.8f;
        if (bump > 0)
        {
            if (leftBump) p.Pulse(bump, 0, 70, 30);
            if (rightBump) p.Pulse(0, bump, 70, 30);
        }
    }

    /// <summary>The stick at its edge, with some hysteresis so resting on the edge does not chatter.</summary>
    private static bool Edge(byte x, byte y, bool before)
    {
        var dx = (x - 128) / 128.0;
        var dy = (y - 128) / 128.0;
        var d = dx * dx + dy * dy;
        return before ? d > 0.80 : d > 0.92;
    }
}
