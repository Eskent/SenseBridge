using System.Buffers.Binary;
using SenseBridge.Hid;
using Serilog;

namespace SenseBridge.Protocol.DualShock4;

/// <summary>DualShock 4 (v1/v2) over USB or Bluetooth. Layouts: docs/PROTOCOL.md §7.</summary>
public sealed class DualShock4Protocol(Transport transport) : IControllerProtocol
{
    // §7 framing
    private const byte InputUsbId = 0x01;
    private const int InputUsbSize = 64;
    private const byte InputBtId = 0x11;
    private const int InputBtSize = 78;
    private const int InputBtMinimalSize = 10;
    private const byte OutputUsbId = 0x05;
    private const int OutputUsbSize = 32;
    private const byte OutputBtId = 0x11;
    private const int OutputBtSize = 78;
    private const byte BtHwControl = 0xC0 | 4; // HID | CRC32 | poll interval 4 ms [LNX] DS4_OUTPUT_HWCTL_*
    private const byte FeatureCalibrationBt = 0x05;
    private const int FeatureCalibrationBtSize = 41;
    private const byte FeaturePairing = 0x12;
    private const int FeaturePairingSize = 16;

    // §7 input common offsets
    private const int InButtons = 4, InL2 = 7, InR2 = 8, InGyro = 12, InAccel = 18, InStatus = 29;
    private const int InNumTouch = 32, InTouch = 33;

    // §7 output common offsets / flags
    private const byte Flag0Motor = 0x01, Flag0Led = 0x02;

    private SensorCalibration _calibration = SensorCalibration.Nominal;

    public SensorCalibration Calibration => _calibration;

    public ControllerKind Kind => ControllerKind.DualShock4;
    public Transport Transport { get; } = transport;
    public int InputBufferSize => InputBtSize;
    public int OutputReportSize => Transport == Transport.Usb ? OutputUsbSize : OutputBtSize;

    public ControllerInfo Initialize(IHidDevice device)
    {
        Span<byte> buf = stackalloc byte[FeatureCalibrationBtSize];

        if (Transport == Transport.Bluetooth)
        {
            // Reading 0x05 switches BT to the full 0x11 report. Sensor calibration for DS4 is a Phase 2 TODO.
            try
            {
                buf.Clear();
                buf[0] = FeatureCalibrationBt;
                device.GetFeature(buf);
            }
            catch (HidException ex)
            {
                Log.Warning(ex, "DS4 calibration read failed");
            }
        }

        string? mac = null;
        if (Transport == Transport.Usb)
        {
            try
            {
                var pair = buf[..FeaturePairingSize];
                pair.Clear();
                pair[0] = FeaturePairing;
                if (device.GetFeature(pair) >= 7)
                    mac = InputHelpers.FormatMac(pair[1..7]);
            }
            catch (HidException ex)
            {
                Log.Warning(ex, "DS4 pairing info read failed");
            }
        }
        else
        {
            mac = device.Info.SerialNumber;
        }

        Log.Information("DS4 init: {Transport} mac={Mac}", Transport, mac);
        return new ControllerInfo(Kind, Transport, mac, null, null, false);
    }

    public bool TryParseInput(ReadOnlySpan<byte> report, ref ControllerState state)
    {
        if (report.IsEmpty) return false;

        if (Transport == Transport.Usb && report[0] == InputUsbId && report.Length >= InputUsbSize)
        {
            ParseFull(report[1..], ref state);
            return true;
        }
        if (Transport == Transport.Bluetooth)
        {
            if (report[0] == InputBtId && report.Length >= InputBtSize)
            {
                if (!Crc32.Verify(Crc32.InputSeed, report[..InputBtSize])) return false;
                ParseFull(report[3..], ref state);
                return true;
            }
            if (report[0] == InputUsbId && report.Length >= InputBtMinimalSize)
            {
                state.SimpleMode = true;
                ParseSticksButtons(report[1..], ref state);
                return true;
            }
        }
        return false;
    }

    private static void ParseSticksButtons(ReadOnlySpan<byte> p, ref ControllerState s)
    {
        s.LeftX = p[0];
        s.LeftY = p[1];
        s.RightX = p[2];
        s.RightY = p[3];
        var b = InputHelpers.DecodeCommonButtons(p[InButtons], p[InButtons + 1]);
        var b2 = p[InButtons + 2];
        if ((b2 & 0x01) != 0) b |= Buttons.PS;
        if ((b2 & 0x02) != 0) b |= Buttons.Touchpad;
        s.Buttons = b;
        s.Sequence = (byte)(b2 >> 2);
        s.L2 = p[InL2];
        s.R2 = p[InR2];
    }

    private void ParseFull(ReadOnlySpan<byte> p, ref ControllerState s)
    {
        s.SimpleMode = false;
        ParseSticksButtons(p, ref s);

        s.GyroRawX = BinaryPrimitives.ReadInt16LittleEndian(p[InGyro..]);
        s.GyroRawY = BinaryPrimitives.ReadInt16LittleEndian(p[(InGyro + 2)..]);
        s.GyroRawZ = BinaryPrimitives.ReadInt16LittleEndian(p[(InGyro + 4)..]);
        s.AccelRawX = BinaryPrimitives.ReadInt16LittleEndian(p[InAccel..]);
        s.AccelRawY = BinaryPrimitives.ReadInt16LittleEndian(p[(InAccel + 2)..]);
        s.AccelRawZ = BinaryPrimitives.ReadInt16LittleEndian(p[(InAccel + 4)..]);
        _calibration.Apply(ref s);
        s.SensorTimestamp = BinaryPrimitives.ReadUInt16LittleEndian(p[9..]);

        if (p[InNumTouch] > 0)
        {
            // Latest touch report: timestamp byte, then two 4-byte points (§7, same packing as §3.5).
            InputHelpers.DecodeTouch(p.Slice(InTouch + 1, 4), ref s.Touch0);
            InputHelpers.DecodeTouch(p.Slice(InTouch + 5, 4), ref s.Touch1);
        }

        // Battery [LNX] dualshock4_parse_report: meaning depends on the cable bit.
        var st0 = p[InStatus];
        var level = st0 & 0x0F;
        var cable = (st0 & 0x10) != 0;
        if (cable)
        {
            (s.Charging, s.BatteryPercent) = level switch
            {
                < 10 => (ChargingState.Charging, (byte)(level * 10 + 5)),
                10 or 11 => (ChargingState.Full, (byte)100),
                _ => (ChargingState.Error, (byte)0),
            };
        }
        else
        {
            s.Charging = ChargingState.Discharging;
            s.BatteryPercent = (byte)Math.Min(level * 10 + 5, 100);
        }
    }

    public void BuildOutput(in OutputState output, Span<byte> report)
    {
        report = report[..OutputReportSize];
        report.Clear();

        Span<byte> c;
        if (Transport == Transport.Usb)
        {
            report[0] = OutputUsbId;
            c = report.Slice(1, 10);
        }
        else
        {
            report[0] = OutputBtId;
            report[1] = BtHwControl;
            report[2] = 0; // audio control
            c = report.Slice(3, 10);
        }

        c[0] = Flag0Motor | Flag0Led;
        c[3] = output.RumbleRight;
        c[4] = output.RumbleLeft;
        c[5] = output.LightbarR;
        c[6] = output.LightbarG;
        c[7] = output.LightbarB;

        if (Transport == Transport.Bluetooth)
            Crc32.Append(Crc32.OutputSeed, report);
    }
}
