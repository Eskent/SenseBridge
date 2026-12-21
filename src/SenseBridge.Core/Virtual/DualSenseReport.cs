using System.Buffers.Binary;
using SenseBridge.Protocol;
using DS = SenseBridge.Protocol.DualSense.DS;

namespace SenseBridge.Virtual;

/// <summary>What a game asked of a virtual DualSense in output report <c>0x02</c>: only what its flags mark as valid.</summary>
public struct DualSenseGameOutput
{
    public bool HasRumble;
    public byte RumbleLeft, RumbleRight;
    public bool HasLeftTrigger, HasRightTrigger;
    public TriggerEffect LeftTrigger, RightTrigger;
    public bool HasLightbar;
    public byte LightbarR, LightbarG, LightbarB;
    public bool HasPlayerLeds;
    public byte PlayerLeds;
    public bool HasMuteLed;
    public MuteLed MuteLed;
}

/// <summary>
/// The wired DualSense's reports for the virtual DualSense (PROTOCOL.md §3, §4; SPEC §10.3). Input is the real
/// controller's own report with the mapped sticks, triggers and buttons written over it, so motion, touch, battery,
/// timestamps and every byte SenseBridge does not interpret reach the game unchanged. Writing allocates nothing.
/// </summary>
public static class DualSenseReport
{
    public const int InputLength = DS.InputUsbSize;
    private const int PayloadLength = DS.InputUsbSize - 1;

    /// <summary>
    /// Report <c>0x01</c> (64 bytes). <paramref name="raw"/> is the real controller's latest input report (USB
    /// <c>0x01</c> or Bluetooth <c>0x31</c>); when it is neither (Bluetooth simple mode, a DualShock 4), the report is
    /// built from <paramref name="mapped"/> alone.
    /// </summary>
    public static void WriteInput(ReadOnlySpan<byte> raw, in ControllerState mapped, byte counter, Span<byte> r)
    {
        r = r[..InputLength];
        var p = r[1..];
        if (raw.Length >= DS.InputUsbSize && raw[0] == DS.InputUsbId) raw.Slice(1, PayloadLength).CopyTo(p);
        else if (raw.Length >= 2 + PayloadLength && raw[0] == DS.InputBtId) raw.Slice(2, PayloadLength).CopyTo(p);
        else BuildPayload(mapped, counter, p);
        r[0] = DS.InputUsbId;

        p[DS.InLX] = mapped.LeftX;
        p[DS.InLY] = mapped.LeftY;
        p[DS.InRX] = mapped.RightX;
        p[DS.InRY] = mapped.RightY;
        p[DS.InL2] = mapped.L2;
        p[DS.InR2] = mapped.R2;
        WriteButtons(mapped.Buttons, p.Slice(DS.InButtons, 3));
    }

    /// <summary>Buttons bytes 0–2 (PROTOCOL.md §3.3): hat and face, shoulders and sticks, system and Edge.</summary>
    internal static void WriteButtons(Buttons b, Span<byte> p)
    {
        var b0 = Hat(b);
        if ((b & Buttons.Square) != 0) b0 |= 0x10;
        if ((b & Buttons.Cross) != 0) b0 |= 0x20;
        if ((b & Buttons.Circle) != 0) b0 |= 0x40;
        if ((b & Buttons.Triangle) != 0) b0 |= 0x80;
        var b1 = 0;
        if ((b & Buttons.L1) != 0) b1 |= 0x01;
        if ((b & Buttons.R1) != 0) b1 |= 0x02;
        if ((b & Buttons.L2) != 0) b1 |= 0x04;
        if ((b & Buttons.R2) != 0) b1 |= 0x08;
        if ((b & Buttons.Create) != 0) b1 |= 0x10;
        if ((b & Buttons.Options) != 0) b1 |= 0x20;
        if ((b & Buttons.L3) != 0) b1 |= 0x40;
        if ((b & Buttons.R3) != 0) b1 |= 0x80;
        var b2 = p[2] & 0x08; // a bit we do not interpret stays as the controller sent it
        if ((b & Buttons.PS) != 0) b2 |= 0x01;
        if ((b & Buttons.Touchpad) != 0) b2 |= 0x02;
        if ((b & Buttons.Mute) != 0) b2 |= 0x04;
        if ((b & Buttons.FnLeft) != 0) b2 |= 0x10;
        if ((b & Buttons.FnRight) != 0) b2 |= 0x20;
        if ((b & Buttons.PaddleLeft) != 0) b2 |= 0x40;
        if ((b & Buttons.PaddleRight) != 0) b2 |= 0x80;
        p[0] = (byte)b0;
        p[1] = (byte)b1;
        p[2] = (byte)b2;
    }

    private static int Hat(Buttons b)
    {
        bool up = (b & Buttons.DpadUp) != 0, down = (b & Buttons.DpadDown) != 0;
        bool left = (b & Buttons.DpadLeft) != 0, right = (b & Buttons.DpadRight) != 0;
        return (up, right, down, left) switch
        {
            (true, false, false, false) => 0,
            (true, true, false, false) => 1,
            (false, true, false, false) => 2,
            (false, true, true, false) => 3,
            (false, false, true, false) => 4,
            (false, false, true, true) => 5,
            (false, false, false, true) => 6,
            (true, false, false, true) => 7,
            _ => 8,
        };
    }

    /// <summary>A payload from decoded state only: what a DualSense without a full report of its own would send.</summary>
    private static void BuildPayload(in ControllerState s, byte counter, Span<byte> p)
    {
        p.Clear();
        p[DS.InSeq] = counter;
        BinaryPrimitives.WriteInt16LittleEndian(p[DS.InGyro..], s.GyroRawX);
        BinaryPrimitives.WriteInt16LittleEndian(p[(DS.InGyro + 2)..], s.GyroRawY);
        BinaryPrimitives.WriteInt16LittleEndian(p[(DS.InGyro + 4)..], s.GyroRawZ);
        BinaryPrimitives.WriteInt16LittleEndian(p[DS.InAccel..], s.AccelRawX);
        BinaryPrimitives.WriteInt16LittleEndian(p[(DS.InAccel + 2)..], s.AccelRawY);
        BinaryPrimitives.WriteInt16LittleEndian(p[(DS.InAccel + 4)..], s.AccelRawZ);
        BinaryPrimitives.WriteUInt32LittleEndian(p[DS.InTimestamp..], s.SensorTimestamp);
        WriteTouch(s.Touch0, p.Slice(DS.InTouch, 4));
        WriteTouch(s.Touch1, p.Slice(DS.InTouch + 4, 4));
        var level = Math.Clamp(s.BatteryPercent / 10, 0, 10);
        var charging = s.Charging switch
        {
            ChargingState.Charging => 0x1,
            ChargingState.Full => 0x2,
            _ => 0x0,
        };
        p[DS.InStatus] = (byte)((charging << 4) | level);
        p[DS.InStatus + 1] = (byte)((s.HeadphonesConnected ? 0x01 : 0) | (s.MicConnected ? 0x02 : 0));
    }

    private static void WriteTouch(in TouchPoint t, Span<byte> p)
    {
        p[0] = (byte)((t.Active ? 0 : 0x80) | (t.Id & 0x7F));
        p[1] = (byte)t.X;
        p[2] = (byte)(((t.X >> 8) & 0x0F) | ((t.Y & 0x0F) << 4));
        p[3] = (byte)(t.Y >> 4);
    }

    /// <summary>Output report <c>0x02</c> (USB, 48 bytes or more) into what the game asked for.</summary>
    public static bool TryParseOutput(ReadOnlySpan<byte> r, out DualSenseGameOutput o)
    {
        o = default;
        if (r.Length < 1 + DS.OutCommonSize || r[0] != DS.OutputUsbId) return false;
        var c = r.Slice(1, DS.OutCommonSize);
        var flag0 = c[DS.OutFlag0];
        var flag1 = c[DS.OutFlag1];
        if ((flag0 & (DS.Flag0CompatibleVibration | DS.Flag0HapticsSelect)) != 0)
        {
            o.HasRumble = true;
            o.RumbleRight = c[DS.OutMotorRight];
            o.RumbleLeft = c[DS.OutMotorLeft];
        }
        if ((flag0 & DS.Flag0RightTrigger) != 0)
        {
            o.HasRightTrigger = true;
            c.Slice(DS.OutRightTrigger, TriggerEffect.Size).CopyTo(o.RightTrigger);
        }
        if ((flag0 & DS.Flag0LeftTrigger) != 0)
        {
            o.HasLeftTrigger = true;
            c.Slice(DS.OutLeftTrigger, TriggerEffect.Size).CopyTo(o.LeftTrigger);
        }
        if ((flag1 & DS.Flag1MicMuteLed) != 0)
        {
            o.HasMuteLed = true;
            o.MuteLed = (MuteLed)Math.Min(c[DS.OutMuteLed], (byte)MuteLed.Pulse);
        }
        if ((flag1 & DS.Flag1Lightbar) != 0)
        {
            o.HasLightbar = true;
            (o.LightbarR, o.LightbarG, o.LightbarB) = (c[DS.OutLightbarR], c[DS.OutLightbarG], c[DS.OutLightbarB]);
        }
        if ((flag1 & DS.Flag1PlayerLeds) != 0)
        {
            o.HasPlayerLeds = true;
            o.PlayerLeds = (byte)(c[DS.OutPlayerLeds] & 0x1F);
        }
        return true;
    }
}
