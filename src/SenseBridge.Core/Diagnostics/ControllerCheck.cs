using System.Globalization;
using System.Text;
using SenseBridge.Protocol;

namespace SenseBridge.Diagnostics;

/// <summary>The steps of the controller check, in order.</summary>
public enum CheckStep
{
    Buttons,
    Sticks,
    Triggers,
    Touchpad,
    Motion,
    Rumble,
    AdaptiveTriggers,
    Lights,
}

public enum CheckOutcome
{
    Pending,
    Passed,
    Failed,
    Skipped,
}

/// <summary>
/// The two-minute controller check in Lab: press every button, move the sticks around, pull the triggers, touch the
/// pad's corners, hold still and turn the controller, then say whether the rumble, the triggers and the lights were
/// felt and seen. The first five are judged from the controller's own reports; the result is a text without the MAC or
/// serial, for owners of Bluetooth, Edge and DualShock 4 setups to send in.
/// </summary>
public sealed class ControllerCheck(ControllerKind kind, Transport transport)
{
    private const int Sectors = 16;
    private const double ReachRadius = 0.85, StickCoverage = 0.9;
    private const int TriggerFull = 250, TriggerRest = 5;
    private const double StillDegPerSec = 20, TurnDegPerSec = 100;
    private const long StillMs = 1000;

    private readonly CheckOutcome[] _outcomes = new CheckOutcome[Enum.GetValues<CheckStep>().Length];
    private readonly bool[] _left = new bool[Sectors], _right = new bool[Sectors];
    private long _stillSince = -1;
    private bool _stillDone;

    public ControllerKind Kind { get; } = kind;
    public Transport Transport { get; } = transport;
    public CheckStep Current { get; private set; } = CheckStep.Buttons;
    public bool Done { get; private set; }

    public CheckOutcome OutcomeOf(CheckStep step) => _outcomes[(int)step];

    /// <summary>The step needs the user's answer: something to feel or see, which no report can tell.</summary>
    public static bool IsManual(CheckStep step) => step is CheckStep.Rumble or CheckStep.AdaptiveTriggers or CheckStep.Lights;

    // ── Measurements ──

    public Buttons Pressed { get; private set; }
    public Buttons Missing => ButtonsOf(Kind) & ~Pressed;
    public double LeftCoverage => _left.Count(s => s) / (double)Sectors;
    public double RightCoverage => _right.Count(s => s) / (double)Sectors;

    /// <summary>How far each stick sat from the centre when the step began (0–127): drift a dead zone must cover.</summary>
    public int LeftRest { get; private set; } = -1;

    public int RightRest { get; private set; } = -1;
    public (int Min, int Max) L2 { get; private set; } = (255, 0);
    public (int Min, int Max) R2 { get; private set; } = (255, 0);

    /// <summary>Touchpad quarters touched: bit 0 top left, 1 top right, 2 bottom left, 3 bottom right.</summary>
    public int Quarters { get; private set; }

    /// <summary>The largest turning rate seen while the controller lay still (deg/s): sensor noise.</summary>
    public double GyroNoise { get; private set; }

    public double GyroPeak { get; private set; }

    /// <summary>The buttons a controller of this kind has (the analog L2/R2 are checked as triggers).</summary>
    public static Buttons ButtonsOf(ControllerKind kind)
    {
        var all = Buttons.Square | Buttons.Cross | Buttons.Circle | Buttons.Triangle | Buttons.L1 | Buttons.R1 | Buttons.Create |
                  Buttons.Options | Buttons.L3 | Buttons.R3 | Buttons.PS | Buttons.Touchpad | Buttons.DpadUp | Buttons.DpadRight |
                  Buttons.DpadDown | Buttons.DpadLeft;
        return kind switch
        {
            ControllerKind.DualShock4 => all,
            ControllerKind.DualSenseEdge => all | Buttons.Mute | Buttons.FnLeft | Buttons.FnRight | Buttons.PaddleLeft | Buttons.PaddleRight,
            _ => all | Buttons.Mute,
        };
    }

    /// <summary>One report: the current step measures and moves on once it is done.</summary>
    public void Feed(in ControllerState s, long nowMs)
    {
        if (Done) return;
        switch (Current)
        {
            case CheckStep.Buttons:
                Pressed |= s.Buttons & ButtonsOf(Kind);
                if (Missing == Buttons.None) Pass();
                break;
            case CheckStep.Sticks:
                if (LeftRest < 0) (LeftRest, RightRest) = (Offset(s.LeftX, s.LeftY), Offset(s.RightX, s.RightY));
                Reach(_left, s.LeftX, s.LeftY);
                Reach(_right, s.RightX, s.RightY);
                if (LeftCoverage >= StickCoverage && RightCoverage >= StickCoverage) Pass();
                break;
            case CheckStep.Triggers:
                L2 = (Math.Min(L2.Min, s.L2), Math.Max(L2.Max, s.L2));
                R2 = (Math.Min(R2.Min, s.R2), Math.Max(R2.Max, s.R2));
                if (L2.Max >= TriggerFull && R2.Max >= TriggerFull && L2.Min <= TriggerRest && R2.Min <= TriggerRest) Pass();
                break;
            case CheckStep.Touchpad:
                Touch(s.Touch0);
                Touch(s.Touch1);
                if (Quarters == 0b1111) Pass();
                break;
            case CheckStep.Motion:
                var rate = Math.Sqrt(s.Gyro.X * s.Gyro.X + s.Gyro.Y * s.Gyro.Y + s.Gyro.Z * s.Gyro.Z);
                if (!_stillDone)
                {
                    // Lying still for a second first: the noise; any movement starts the second again.
                    if (rate > StillDegPerSec)
                    {
                        _stillSince = -1;
                        GyroNoise = 0;
                        break;
                    }
                    if (_stillSince < 0) _stillSince = nowMs;
                    GyroNoise = Math.Max(GyroNoise, rate);
                    _stillDone = nowMs - _stillSince >= StillMs;
                    break;
                }
                GyroPeak = Math.Max(GyroPeak, rate);
                if (GyroPeak >= TurnDegPerSec) Pass();
                break;
        }
    }

    /// <summary>True while the motion step still waits for the controller to lie still.</summary>
    public bool WaitingForStill => Current == CheckStep.Motion && !_stillDone;

    /// <summary>The answer to a step to feel or see.</summary>
    public void Answer(bool yes)
    {
        if (Done || !IsManual(Current)) return;
        Finish(yes ? CheckOutcome.Passed : CheckOutcome.Failed);
    }

    public void Skip()
    {
        if (!Done) Finish(CheckOutcome.Skipped);
    }

    private void Pass() => Finish(CheckOutcome.Passed);

    private void Finish(CheckOutcome outcome)
    {
        _outcomes[(int)Current] = outcome;
        if (Current == CheckStep.Lights) Done = true;
        else Current++;
    }

    private static int Offset(byte x, byte y) => Math.Max(Math.Abs(x - 128), Math.Abs(y - 128));

    private static void Reach(bool[] sectors, byte x, byte y)
    {
        double dx = (x - 128) / 127.0, dy = (y - 128) / 127.0;
        if (Math.Sqrt(dx * dx + dy * dy) < ReachRadius) return;
        var angle = Math.Atan2(dy, dx) + Math.PI; // 0..2π
        sectors[Math.Min(Sectors - 1, (int)(angle / (2 * Math.PI) * Sectors))] = true;
    }

    private void Touch(in TouchPoint t)
    {
        if (!t.Active) return;
        // The pad is 1920 wide; its height differs by model, so the middle is taken from the model.
        var middle = Kind == ControllerKind.DualShock4 ? 471 : 540;
        Quarters |= 1 << ((t.X >= 960 ? 1 : 0) + (t.Y >= middle ? 2 : 0));
    }

    /// <summary>The result as a text file: the setup, each step and its numbers. No MAC, no serial number.</summary>
    public string Report(string appVersion, string windows, string? firmware, string? hardware, double inputHz, long lost)
    {
        var b = new StringBuilder();
        var inv = CultureInfo.InvariantCulture;
        b.AppendLine(inv, $"SenseBridge controller check · {DateTime.Now:yyyy-MM-dd HH:mm}");
        b.AppendLine(inv, $"SenseBridge {appVersion} · {windows}");
        b.AppendLine(inv, $"Controller: {Kind} over {Transport} · firmware {firmware ?? "?"} · hardware {hardware ?? "?"}");
        b.AppendLine(inv, $"Input: {inputHz:0} Hz · lost reports {lost}");
        b.AppendLine();
        foreach (var step in Enum.GetValues<CheckStep>())
        {
            var detail = step switch
            {
                CheckStep.Buttons => Missing == Buttons.None ? "all pressed" : $"not pressed: {Missing}",
                CheckStep.Sticks => string.Create(inv, $"coverage left {LeftCoverage:P0}, right {RightCoverage:P0}; offset at rest left {LeftRest}, right {RightRest} of 127"),
                CheckStep.Triggers => string.Create(inv, $"L2 {L2.Min}–{L2.Max}, R2 {R2.Min}–{R2.Max} of 255"),
                CheckStep.Touchpad => string.Create(inv, $"quarters touched {Convert.ToString(Quarters, 2).PadLeft(4, '0')}"),
                CheckStep.Motion => string.Create(inv, $"noise at rest {GyroNoise:0.0} deg/s, fastest turn {GyroPeak:0} deg/s"),
                _ => "",
            };
            b.AppendLine(string.Create(inv, $"{step,-17} {OutcomeOf(step),-8} {detail}").TrimEnd());
        }
        return b.ToString();
    }
}
