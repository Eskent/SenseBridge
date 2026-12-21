using System.Buffers.Binary;
using SenseBridge.Protocol;

namespace SenseBridge.Virtual;

/// <summary>What a game asked of a virtual DualShock 4 (output report <c>0x05</c>).</summary>
public readonly record struct Ds4Output(bool HasRumble, byte Large, byte Small, bool HasLightbar, byte R, byte G, byte B);

/// <summary>
/// The wired DualShock 4's reports, as Linux's <c>dualshock4_input_report_usb</c> lays them out (PROTOCOL.md §7, §12.5;
/// facts also in <c>refs/dsz/crates/ds-proto/src/virtual_pad.rs</c>, MIT). The DualSense's motion sensors use the same
/// format and calibration layout, so raw values and calibration pass through; touch rows are rescaled from 1080 to 942.
/// Writing the input report allocates nothing.
/// </summary>
public static class Ds4Report
{
    public const int InputLength = 64;
    public const int TouchHeight = 942;

    public static void WriteInput(in ControllerState s, byte counter, Span<byte> r)
    {
        r = r[..InputLength];
        r.Clear();
        r[0] = 0x01;
        r[1] = s.LeftX;
        r[2] = s.LeftY;
        r[3] = s.RightX;
        r[4] = s.RightY;
        var b = s.Buttons;
        var face = Hat(b);
        if ((b & Buttons.Square) != 0) face |= 0x10;
        if ((b & Buttons.Cross) != 0) face |= 0x20;
        if ((b & Buttons.Circle) != 0) face |= 0x40;
        if ((b & Buttons.Triangle) != 0) face |= 0x80;
        r[5] = (byte)face;
        var shoulders = 0;
        if ((b & Buttons.L1) != 0) shoulders |= 0x01;
        if ((b & Buttons.R1) != 0) shoulders |= 0x02;
        if ((b & Buttons.L2) != 0) shoulders |= 0x04;
        if ((b & Buttons.R2) != 0) shoulders |= 0x08;
        if ((b & Buttons.Create) != 0) shoulders |= 0x10; // Share
        if ((b & Buttons.Options) != 0) shoulders |= 0x20;
        if ((b & Buttons.L3) != 0) shoulders |= 0x40;
        if ((b & Buttons.R3) != 0) shoulders |= 0x80;
        r[6] = (byte)shoulders;
        var special = (counter & 0x3F) << 2;
        if ((b & Buttons.PS) != 0) special |= 0x01;
        if ((b & Buttons.Touchpad) != 0) special |= 0x02;
        r[7] = (byte)special;
        r[8] = s.L2;
        r[9] = s.R2;
        // Sensor timestamp: the DualSense counts 1/3 µs, the DualShock 4 16/3 µs.
        BinaryPrimitives.WriteUInt16LittleEndian(r[10..], (ushort)(s.SensorTimestamp / 16));
        BinaryPrimitives.WriteInt16LittleEndian(r[13..], s.GyroRawX);
        BinaryPrimitives.WriteInt16LittleEndian(r[15..], s.GyroRawY);
        BinaryPrimitives.WriteInt16LittleEndian(r[17..], s.GyroRawZ);
        BinaryPrimitives.WriteInt16LittleEndian(r[19..], s.AccelRawX);
        BinaryPrimitives.WriteInt16LittleEndian(r[21..], s.AccelRawY);
        BinaryPrimitives.WriteInt16LittleEndian(r[23..], s.AccelRawZ);
        r[30] = Status(s);
        r[33] = 1; // one touch report follows
        r[34] = counter;
        Touch(s.Touch0, r.Slice(35, 4));
        Touch(s.Touch1, r.Slice(39, 4));
    }

    /// <summary>Hat switch: 0 up, clockwise to 7 up-left, 8 released.</summary>
    internal static int Hat(Buttons b)
    {
        bool up = (b & Buttons.DpadUp) != 0, down = (b & Buttons.DpadDown) != 0;
        bool left = (b & Buttons.DpadLeft) != 0, right = (b & Buttons.DpadRight) != 0;
        return (up, right, down, left) switch
        {
            (true, false, false, false) => 0,
            (true, true, false, _) => 1,
            (false, true, false, false) => 2,
            (false, true, true, _) => 3,
            (false, false, true, false) => 4,
            (false, _, true, true) => 5,
            (false, false, false, true) => 6,
            (true, _, false, true) => 7,
            _ => 8,
        };
    }

    /// <summary>Battery 0–10 in the low nibble, the cable bit (0x10) only while charging or full; 11 = full.</summary>
    private static byte Status(in ControllerState s)
    {
        var level = Math.Min(10, s.BatteryPercent / 10);
        return s.Charging switch
        {
            ChargingState.Full => 0x10 | 11,
            ChargingState.Charging => (byte)(0x10 | level),
            _ => (byte)level,
        };
    }

    private static void Touch(in TouchPoint t, Span<byte> b)
    {
        b[0] = (byte)(t.Active ? t.Id & 0x7F : 0x80 | (t.Id & 0x7F));
        var x = Math.Min(t.X, (ushort)0x0FFF);
        var y = (ushort)Math.Min(t.Y * TouchHeight / 1080, 0x0FFF);
        b[1] = (byte)x;
        b[2] = (byte)(((x >> 8) & 0x0F) | ((y & 0x0F) << 4));
        b[3] = (byte)(y >> 4);
    }

    /// <summary>Output report 5 (report id first): flags, then small (right) and large (left) motor, then RGB.</summary>
    public static bool TryParseOutput(ReadOnlySpan<byte> r, out Ds4Output output)
    {
        output = default;
        if (r.Length < 9 || r[0] != 0x05) return false;
        var flags = r[1];
        output = new Ds4Output((flags & 0x01) != 0, r[5], r[4], (flags & 0x02) != 0, r[6], r[7], r[8]);
        return true;
    }

    /// <summary>
    /// Feature report answers, report id first. 0x02: the controller's own calibration in the DualShock 4's USB layout
    /// (the DualSense's 0x05 has the same fields in the same order); 0x12 and 0x81: the pad's MAC, last byte first as
    /// SDL reads it; 0xA3: a firmware date. Null for others.
    /// </summary>
    public static byte[]? Feature(byte id, in SensorCalibration cal, ReadOnlySpan<byte> mac) => id switch
    {
        0x02 => Calibration(cal),
        0x12 => [0x12, mac[5], mac[4], mac[3], mac[2], mac[1], mac[0], 0x08, 0x25, 0x00, 0, 0, 0, 0, 0, 0],
        0x81 => [0x81, mac[5], mac[4], mac[3], mac[2], mac[1], mac[0]],
        0xA3 => Firmware(),
        _ => null,
    };

    /// <summary>
    /// Rebuilds the calibration report from the parsed calibration: the same bias, and plus/minus values with the same
    /// spans, so a game computes exactly what SenseBridge computes. Uncalibrated: nominal (raw ≈ 16 per deg/s, 8192 per g).
    /// </summary>
    internal static byte[] Calibration(in SensorCalibration cal)
    {
        var r = new byte[37];
        r[0] = 0x02;
        var c = cal.IsCalibrated ? cal : Nominal;
        Gyro(r, 1, 7, c.GyroX);
        Gyro(r, 3, 11, c.GyroY);
        Gyro(r, 5, 15, c.GyroZ);
        var speed2x = c.GyroX.Numer / (int)SensorCalibration.DualSenseGyroResPerDegS;
        Put(r, 19, speed2x / 2);
        Put(r, 21, speed2x - speed2x / 2);
        Accel(r, 23, c.AccelX);
        Accel(r, 27, c.AccelY);
        Accel(r, 31, c.AccelZ);
        return r;

        static void Gyro(byte[] r, int biasAt, int plusAt, AxisCalibration a)
        {
            Put(r, biasAt, a.Bias);
            var plus = (a.Denom + 1) / 2;
            Put(r, plusAt, plus);
            Put(r, plusAt + 2, plus - a.Denom);
        }

        static void Accel(byte[] r, int at, AxisCalibration a)
        {
            var plus = a.Bias + a.Denom / 2;
            Put(r, at, plus);
            Put(r, at + 2, plus - a.Denom);
        }

        static void Put(byte[] r, int at, int v) => BinaryPrimitives.WriteInt16LittleEndian(r.AsSpan(at), (short)v);
    }

    /// <summary>Nominal sensors as a DualShock 4 calibration: gyro 1024·speed/span = 1/16 deg/s per LSB, accel ±8192.</summary>
    private static SensorCalibration Nominal => new()
    {
        GyroX = new AxisCalibration { Bias = 0, Numer = 32 * 1024, Denom = 512 },
        GyroY = new AxisCalibration { Bias = 0, Numer = 32 * 1024, Denom = 512 },
        GyroZ = new AxisCalibration { Bias = 0, Numer = 32 * 1024, Denom = 512 },
        AccelX = new AxisCalibration { Bias = 0, Numer = 2 * 8192, Denom = 16384 },
        AccelY = new AxisCalibration { Bias = 0, Numer = 2 * 8192, Denom = 16384 },
        AccelZ = new AxisCalibration { Bias = 0, Numer = 2 * 8192, Denom = 16384 },
        IsCalibrated = true,
    };

    private static byte[] Firmware()
    {
        var r = new byte[49];
        r[0] = 0xA3;
        "Sep 21 2018"u8.CopyTo(r.AsSpan(1));
        "04:50:51"u8.CopyTo(r.AsSpan(17));
        return r;
    }
}
