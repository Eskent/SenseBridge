using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace SenseBridge.Diagnostics;

/// <summary>
/// Builds a synthetic DualSense USB session log (no real controller, no personal data) for demo mode,
/// screenshots and tests. Layout follows PROTOCOL.md §3: circling sticks, trigger ramps, a button tour,
/// gentle gyro motion and a touchpad swipe.
/// </summary>
public static class DemoSession
{
    private const int RateHz = 250;

    private static readonly (byte Byte, byte Mask, int Hat)[] ButtonTour =
    [
        (0, 0x20, -1), (0, 0x40, -1), (0, 0x10, -1), (0, 0x80, -1),      // Cross, Circle, Square, Triangle
        (0, 0x00, 0), (0, 0x00, 2), (0, 0x00, 4), (0, 0x00, 6),          // D-pad up, right, down, left
        (1, 0x01, -1), (1, 0x02, -1), (1, 0x10, -1), (1, 0x20, -1),      // L1, R1, Create, Options
        (1, 0x40, -1), (1, 0x80, -1), (2, 0x01, -1), (2, 0x02, -1),      // L3, R3, PS, Touchpad
        (2, 0x04, -1),                                                   // Mute
    ];

    public static void Write(TextWriter writer, double seconds = 12)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteLine("# SenseBridge session log v2 (synthetic demo, generated)");
        writer.WriteLine("# kind=DualSense transport=Usb");
        writer.WriteLine("# columns: +milliseconds  IN|OUT  report bytes (hex, report ID first)");

        var report = new byte[64];
        var line = new StringBuilder(256);
        // Whole multiples of 256 reports, so the 8-bit sequence counter continues cleanly when the demo loops.
        var count = Math.Max(256, (int)(seconds * RateHz) / 256 * 256);
        for (var i = 0; i < count; i++)
        {
            var t = i / (double)RateHz;
            Fill(report, t, (byte)i);
            line.Clear();
            line.Append('+').Append((t * 1000).ToString("0.000", CultureInfo.InvariantCulture)).Append("  IN  ");
            foreach (var b in report) line.Append(b.ToString("X2", CultureInfo.InvariantCulture)).Append(' ');
            writer.WriteLine(line.ToString().TrimEnd());
        }
    }

    private static void Fill(byte[] r, double t, byte seq)
    {
        Array.Clear(r);
        r[0] = 0x01;
        var p = r.AsSpan(1);

        p[0] = Stick(128 + 100 * Math.Cos(2 * Math.PI * t / 3));
        p[1] = Stick(128 + 100 * Math.Sin(2 * Math.PI * t / 3));
        p[2] = Stick(128 + 90 * Math.Sin(2 * Math.PI * t / 4));
        p[3] = Stick(128 + 60 * Math.Sin(4 * Math.PI * t / 4));
        p[4] = Stick(255 * Triangle(t / 2));
        p[5] = Stick(255 * Triangle(t / 2 + .5));
        p[6] = seq;

        // Buttons: one at a time, 0.35 s each, with short gaps.
        p[7] = 0x08; // hat released
        var slot = (int)(t / 0.35);
        if (t % 0.35 < 0.25)
        {
            var (b, mask, hat) = ButtonTour[slot % ButtonTour.Length];
            if (hat >= 0) p[7] = (byte)hat;
            else p[7 + b] |= mask;
        }
        if (p[4] > 30) p[8] |= 0x04; // L2 digital
        if (p[5] > 30) p[8] |= 0x08; // R2 digital

        // Gyro: nominal ~16 LSB per deg/s; accel 8192 LSB per g, gravity on Y.
        BinaryPrimitives.WriteInt16LittleEndian(p[15..], (short)(16 * 40 * Math.Sin(2 * Math.PI * t / 2.5)));
        BinaryPrimitives.WriteInt16LittleEndian(p[17..], (short)(16 * 25 * Math.Sin(2 * Math.PI * t / 3.7)));
        BinaryPrimitives.WriteInt16LittleEndian(p[19..], (short)(16 * 15 * Math.Cos(2 * Math.PI * t / 4.1)));
        BinaryPrimitives.WriteInt16LittleEndian(p[21..], (short)(8192 * .08 * Math.Sin(2 * Math.PI * t / 3)));
        BinaryPrimitives.WriteInt16LittleEndian(p[23..], (short)(8192 * (1 + .03 * Math.Sin(2 * Math.PI * t))));
        BinaryPrimitives.WriteInt16LittleEndian(p[25..], (short)(8192 * .1 * Math.Cos(2 * Math.PI * t / 3)));
        BinaryPrimitives.WriteUInt32LittleEndian(p[27..], (uint)(t * 3_000_000)); // 0.33 µs units

        // Touch: one finger swipes left → right during the second half of each 6 s cycle.
        var cycle = t % 6;
        if (cycle is > 3.5 and < 5.5)
        {
            var x = (int)(150 + (cycle - 3.5) / 2 * 1600);
            var y = (int)(540 + 250 * Math.Sin((cycle - 3.5) * Math.PI));
            p[32] = 0x01;
            p[33] = (byte)x;
            p[34] = (byte)(((x >> 8) & 0x0F) | ((y & 0x0F) << 4));
            p[35] = (byte)(y >> 4);
        }
        else
        {
            p[32] = 0x81;
        }
        p[36] = 0x82;

        p[52] = 0x08; // battery level 8 (85 %), discharging
    }

    private static byte Stick(double v) => (byte)Math.Clamp(Math.Round(v), 0, 255);

    private static double Triangle(double x)
    {
        var f = x - Math.Floor(x);
        return f < .5 ? f * 2 : 2 - f * 2;
    }
}
