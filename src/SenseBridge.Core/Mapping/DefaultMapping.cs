using SenseBridge.Protocol;
using SenseBridge.Virtual;

namespace SenseBridge.Mapping;

/// <summary>
/// The standard layout until profiles take over (SPEC §10.7, Phase 4 step C): Cross A, Circle B, Square X,
/// Triangle Y, Create Back, Options Start, PS Guide, the rest by position. Touchpad, mute and the Edge buttons have no
/// Xbox counterpart. Runs on the controller's read thread for every report, so it allocates nothing.
/// </summary>
public static class DefaultMapping
{
    public static void ToXusb(in ControllerState state, ref XusbState pad)
    {
        var b = state.Buttons;
        var x = XusbButtons.None;
        if ((b & Buttons.Cross) != 0) x |= XusbButtons.A;
        if ((b & Buttons.Circle) != 0) x |= XusbButtons.B;
        if ((b & Buttons.Square) != 0) x |= XusbButtons.X;
        if ((b & Buttons.Triangle) != 0) x |= XusbButtons.Y;
        if ((b & Buttons.L1) != 0) x |= XusbButtons.LeftShoulder;
        if ((b & Buttons.R1) != 0) x |= XusbButtons.RightShoulder;
        if ((b & Buttons.Create) != 0) x |= XusbButtons.Back;
        if ((b & Buttons.Options) != 0) x |= XusbButtons.Start;
        if ((b & Buttons.L3) != 0) x |= XusbButtons.LeftThumb;
        if ((b & Buttons.R3) != 0) x |= XusbButtons.RightThumb;
        if ((b & Buttons.PS) != 0) x |= XusbButtons.Guide;
        if ((b & Buttons.DpadUp) != 0) x |= XusbButtons.DpadUp;
        if ((b & Buttons.DpadDown) != 0) x |= XusbButtons.DpadDown;
        if ((b & Buttons.DpadLeft) != 0) x |= XusbButtons.DpadLeft;
        if ((b & Buttons.DpadRight) != 0) x |= XusbButtons.DpadRight;

        pad.Buttons = x;
        pad.LeftTrigger = state.L2;
        pad.RightTrigger = state.R2;
        pad.LeftX = Axis(state.LeftX);
        pad.LeftY = AxisUp(state.LeftY);
        pad.RightX = Axis(state.RightX);
        pad.RightY = AxisUp(state.RightY);
    }

    /// <summary>0–255 (centre 128) to −32768…32767 with the centre at exactly 0, so games' dead zones stay centred.</summary>
    internal static short Axis(byte v) => (short)Math.Clamp((v - 128) * 258, short.MinValue, short.MaxValue);

    /// <summary>A vertical axis: the DualSense reports down as larger, XInput reports up as positive.</summary>
    internal static short AxisUp(byte v) => (short)Math.Clamp((128 - v) * 258, short.MinValue, short.MaxValue);
}
