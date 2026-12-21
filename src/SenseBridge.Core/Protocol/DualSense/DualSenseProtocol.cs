using System.Buffers.Binary;
using SenseBridge.Hid;
using Serilog;

namespace SenseBridge.Protocol.DualSense;

/// <summary>DualSense / DualSense Edge over USB or Bluetooth. Layouts: docs/PROTOCOL.md §3, §4, §6.</summary>
public sealed class DualSenseProtocol(ControllerKind kind, Transport transport) : IControllerProtocol
{
    private SensorCalibration _calibration = SensorCalibration.Nominal;
    private bool _vibrationV2 = kind == ControllerKind.DualSenseEdge;
    private byte _btSeq;
    private int _setupReportsLeft = 2;

    public ControllerKind Kind { get; } = kind;
    public Transport Transport { get; } = transport;
    public int InputBufferSize => DS.InputBtSize;
    public int OutputReportSize => Transport == Transport.Usb ? DS.OutputUsbSize : DS.OutputBtSize;

    /// <summary>Firmware "update version" from feature 0x20 (major &lt;&lt; 8 | minor), 0 if unknown.</summary>
    public ushort UpdateVersion { get; private set; }

    public SensorCalibration Calibration => _calibration;

    public ControllerInfo Initialize(IHidDevice device)
    {
        // Reading calibration also switches a BT controller from the simple 0x01 report to full 0x31 (§3.1).
        Span<byte> buf = stackalloc byte[DS.FeatureFirmwareSize];

        var calOk = false;
        try
        {
            var cal = buf[..DS.FeatureCalibrationSize];
            cal.Clear();
            cal[0] = DS.FeatureCalibration;
            var n = device.GetFeature(cal);
            if (n >= DS.FeatureCalibrationSize - 4)
                calOk = TryParseCalibration(cal, out _calibration);
            if (!calOk) Log.Warning("DualSense calibration invalid, using raw sensor values");
        }
        catch (HidException ex)
        {
            Log.Warning(ex, "DualSense calibration read failed");
        }

        string? mac = null;
        try
        {
            var pair = buf[..DS.FeaturePairingSize];
            pair.Clear();
            pair[0] = DS.FeaturePairing;
            if (device.GetFeature(pair) >= 7)
                mac = InputHelpers.FormatMac(pair[1..7]);
        }
        catch (HidException ex)
        {
            Log.Warning(ex, "DualSense pairing info read failed");
        }

        string? fw = null, hw = null;
        try
        {
            buf.Clear();
            buf[0] = DS.FeatureFirmware;
            if (device.GetFeature(buf) >= 0x2E)
            {
                ParseFirmware(buf, out var hwVer, out var fwVer, out var update);
                hw = $"0x{hwVer:X8}";
                fw = $"0x{fwVer:X8} (update 0x{update:X4})";
                UpdateVersion = update;
                if (update >= DS.VibrationV2MinUpdateVersion) _vibrationV2 = true;
            }
        }
        catch (HidException ex)
        {
            Log.Warning(ex, "DualSense firmware info read failed");
        }

        Log.Information("DualSense init: {Kind} {Transport} mac={Mac} fw={Fw} hw={Hw} cal={Cal} vibV2={V2}",
            Kind, Transport, mac, fw, hw, calOk, _vibrationV2);
        return new ControllerInfo(Kind, Transport, mac, fw, hw, calOk);
    }

    /// <summary>Feature 0x05 → calibration. PROTOCOL.md §3.7.</summary>
    public static bool TryParseCalibration(ReadOnlySpan<byte> r, out SensorCalibration cal)
    {
        cal = SensorCalibration.Nominal;
        if (r.Length < 35 || r[0] != DS.FeatureCalibration) return false;

        int pitchBias = S(r, 1), yawBias = S(r, 3), rollBias = S(r, 5);
        int pitchPlus = S(r, 7), pitchMinus = S(r, 9);
        int yawPlus = S(r, 11), yawMinus = S(r, 13);
        int rollPlus = S(r, 15), rollMinus = S(r, 17);
        var speed2x = S(r, 19) + S(r, 21);

        var gyroNumer = speed2x * (int)SensorCalibration.DualSenseGyroResPerDegS;
        var c = new SensorCalibration
        {
            GyroX = new AxisCalibration { Bias = pitchBias, Numer = gyroNumer, Denom = pitchPlus - pitchMinus },
            GyroY = new AxisCalibration { Bias = yawBias, Numer = gyroNumer, Denom = yawPlus - yawMinus },
            GyroZ = new AxisCalibration { Bias = rollBias, Numer = gyroNumer, Denom = rollPlus - rollMinus },
            AccelX = Accel(S(r, 23), S(r, 25)),
            AccelY = Accel(S(r, 27), S(r, 29)),
            AccelZ = Accel(S(r, 31), S(r, 33)),
            IsCalibrated = true,
        };

        if (speed2x == 0 || c.GyroX.Denom == 0 || c.GyroY.Denom == 0 || c.GyroZ.Denom == 0 ||
            c.AccelX.Denom == 0 || c.AccelY.Denom == 0 || c.AccelZ.Denom == 0)
            return false;

        cal = c;
        return true;

        static short S(ReadOnlySpan<byte> r, int off) => BinaryPrimitives.ReadInt16LittleEndian(r[off..]);

        static AxisCalibration Accel(int plus, int minus)
        {
            var range2g = plus - minus;
            return new AxisCalibration
            {
                Bias = plus - range2g / 2,
                Numer = 2 * (int)SensorCalibration.DualSenseAccelResPerG,
                Denom = range2g,
            };
        }
    }

    /// <summary>Feature 0x20. PROTOCOL.md §6.</summary>
    public static void ParseFirmware(ReadOnlySpan<byte> r, out uint hardware, out uint firmware, out ushort update)
    {
        hardware = BinaryPrimitives.ReadUInt32LittleEndian(r[0x18..]);
        firmware = BinaryPrimitives.ReadUInt32LittleEndian(r[0x1C..]);
        update = BinaryPrimitives.ReadUInt16LittleEndian(r[0x2C..]);
    }

    public bool TryParseInput(ReadOnlySpan<byte> report, ref ControllerState state)
    {
        if (report.IsEmpty) return false;

        if (report[0] == DS.InputBtId && report.Length >= DS.InputBtSize)
        {
            if (!Crc32.Verify(Crc32.InputSeed, report[..DS.InputBtSize])) return false;
            ParseFull(report[2..], ref state);
            return true;
        }

        if (report[0] == DS.InputUsbId)
        {
            if (Transport == Transport.Usb && report.Length >= DS.InputUsbSize)
            {
                ParseFull(report[1..], ref state);
                return true;
            }
            if (Transport == Transport.Bluetooth && report.Length >= DS.InputBtSimpleSize)
            {
                ParseSimple(report, ref state);
                return true;
            }
        }
        return false;
    }

    private void ParseFull(ReadOnlySpan<byte> p, ref ControllerState s)
    {
        s.SimpleMode = false;
        s.LeftX = p[DS.InLX];
        s.LeftY = p[DS.InLY];
        s.RightX = p[DS.InRX];
        s.RightY = p[DS.InRY];
        s.L2 = p[DS.InL2];
        s.R2 = p[DS.InR2];
        s.Sequence = p[DS.InSeq];

        var b = InputHelpers.DecodeCommonButtons(p[DS.InButtons], p[DS.InButtons + 1]);
        var b2 = p[DS.InButtons + 2];
        if ((b2 & 0x01) != 0) b |= Buttons.PS;
        if ((b2 & 0x02) != 0) b |= Buttons.Touchpad;
        if ((b2 & 0x04) != 0) b |= Buttons.Mute;
        if (Kind == ControllerKind.DualSenseEdge)
        {
            if ((b2 & 0x10) != 0) b |= Buttons.FnLeft;
            if ((b2 & 0x20) != 0) b |= Buttons.FnRight;
            if ((b2 & 0x40) != 0) b |= Buttons.PaddleLeft;
            if ((b2 & 0x80) != 0) b |= Buttons.PaddleRight;
        }
        s.Buttons = b;

        s.GyroRawX = BinaryPrimitives.ReadInt16LittleEndian(p[DS.InGyro..]);
        s.GyroRawY = BinaryPrimitives.ReadInt16LittleEndian(p[(DS.InGyro + 2)..]);
        s.GyroRawZ = BinaryPrimitives.ReadInt16LittleEndian(p[(DS.InGyro + 4)..]);
        s.AccelRawX = BinaryPrimitives.ReadInt16LittleEndian(p[DS.InAccel..]);
        s.AccelRawY = BinaryPrimitives.ReadInt16LittleEndian(p[(DS.InAccel + 2)..]);
        s.AccelRawZ = BinaryPrimitives.ReadInt16LittleEndian(p[(DS.InAccel + 4)..]);
        _calibration.Apply(ref s);
        s.SensorTimestamp = BinaryPrimitives.ReadUInt32LittleEndian(p[DS.InTimestamp..]);

        InputHelpers.DecodeTouch(p.Slice(DS.InTouch, 4), ref s.Touch0);
        InputHelpers.DecodeTouch(p.Slice(DS.InTouch + 4, 4), ref s.Touch1);

        // §3.6
        var st0 = p[DS.InStatus];
        var pct = (byte)Math.Min((st0 & 0x0F) * 10 + 5, 100);
        (s.Charging, s.BatteryPercent) = (st0 >> 4) switch
        {
            0x0 => (ChargingState.Discharging, pct),
            0x1 => (ChargingState.Charging, pct),
            0x2 => (ChargingState.Full, (byte)100),
            0xA or 0xB => (ChargingState.Error, (byte)0),
            _ => (ChargingState.Unknown, (byte)0),
        };
        var st1 = p[DS.InStatus + 1];
        s.HeadphonesConnected = (st1 & 0x01) != 0;
        s.MicConnected = (st1 & 0x02) != 0;
    }

    /// <summary>BT reduced report before full mode. PROTOCOL.md §3.4 (unverified layout).</summary>
    private static void ParseSimple(ReadOnlySpan<byte> r, ref ControllerState s)
    {
        s.SimpleMode = true;
        s.LeftX = r[1];
        s.LeftY = r[2];
        s.RightX = r[3];
        s.RightY = r[4];
        var b = InputHelpers.DecodeCommonButtons(r[5], r[6]);
        if ((r[7] & 0x01) != 0) b |= Buttons.PS;
        if ((r[7] & 0x02) != 0) b |= Buttons.Touchpad;
        s.Buttons = b;
        s.L2 = r[8];
        s.R2 = r[9];
    }

    public void BuildOutput(in OutputState output, Span<byte> report)
    {
        report = report[..OutputReportSize];
        report.Clear();

        Span<byte> c;
        if (Transport == Transport.Usb)
        {
            report[0] = DS.OutputUsbId;
            c = report.Slice(1, DS.OutCommonSize);
        }
        else
        {
            report[0] = DS.OutputBtId;
            report[1] = (byte)(_btSeq << 4);
            report[2] = DS.OutputBtTag;
            _btSeq = (byte)((_btSeq + 1) & 0x0F);
            c = report.Slice(3, DS.OutCommonSize);
        }

        WriteCommon(output, c, _vibrationV2, _setupReportsLeft > 0);
        if (_setupReportsLeft > 0) _setupReportsLeft--;

        if (Transport == Transport.Bluetooth)
            Crc32.Append(Crc32.OutputSeed, report);
    }

    /// <summary>The sound route and volumes (PROTOCOL.md §4.4); nothing when untouched.</summary>
    private static void WriteSound(in OutputState o, Span<byte> c)
    {
        switch (o.Sound)
        {
            case SoundRoute.Speaker when o.SpeakerVolume > 0:
                c[DS.OutFlag0] |= DS.Flag0SpeakerVolume | DS.Flag0AudioControl;
                c[DS.OutFlag1] |= DS.Flag1AudioControl2;
                c[DS.OutSpeakerVolume] = (byte)(DS.SpeakerVolumeMin + (DS.SpeakerVolumeMax - DS.SpeakerVolumeMin) * Math.Min((int)o.SpeakerVolume, 100) / 100);
                c[DS.OutAudioControl] = DS.AudioPathSpeaker;
                c[DS.OutAudioControl2] = DS.SpeakerPreamp;
                break;
            case SoundRoute.Headset:
                c[DS.OutFlag0] |= DS.Flag0HeadphoneVolume | DS.Flag0SpeakerVolume | DS.Flag0AudioControl;
                c[DS.OutHeadphoneVolume] = (byte)(DS.HeadphoneVolumeMax * Math.Min((int)o.HeadsetVolume, 100) / 100);
                c[DS.OutSpeakerVolume] = 0;
                c[DS.OutAudioControl] = 0;
                break;
            case SoundRoute.Speaker:
            case SoundRoute.Muted:
                c[DS.OutFlag0] |= DS.Flag0AudioControl;
                c[DS.OutAudioControl] = 0; // path 0 with nothing on the headset: silence
                break;
        }
    }

    /// <summary>Fills the 47-byte common block. PROTOCOL.md §4.2, §4.3.</summary>
    internal static void WriteCommon(in OutputState o, Span<byte> c, bool vibrationV2, bool lightbarSetup)
    {
        // Rumble fields are marked only when no sound drives the actuators (PROTOCOL.md §11).
        var rumble = o.AudioHaptics ? 0 : DS.Flag0HapticsSelect | (vibrationV2 ? 0 : DS.Flag0CompatibleVibration);
        c[DS.OutFlag0] = (byte)(rumble | DS.Flag0RightTrigger | DS.Flag0LeftTrigger);
        c[DS.OutFlag1] = DS.Flag1MicMuteLed | DS.Flag1Lightbar | DS.Flag1PlayerLeds;
        byte flag2 = 0;
        if (vibrationV2 && !o.AudioHaptics) flag2 |= DS.Flag2CompatibleVibration2;
        if (lightbarSetup)
        {
            flag2 |= DS.Flag2LightbarSetup;
            c[DS.OutLightbarSetup] = DS.LightbarSetupLightOut;
        }
        c[DS.OutFlag2] = flag2;

        c[DS.OutMotorRight] = o.RumbleRight;
        c[DS.OutMotorLeft] = o.RumbleLeft;
        c[DS.OutMuteLed] = (byte)o.MuteLed;
        ((ReadOnlySpan<byte>)o.RightTrigger).CopyTo(c.Slice(DS.OutRightTrigger, TriggerEffect.Size));
        ((ReadOnlySpan<byte>)o.LeftTrigger).CopyTo(c.Slice(DS.OutLeftTrigger, TriggerEffect.Size));
        c[DS.OutPlayerLeds] = (byte)(o.PlayerLeds & 0x3F); // bit 5: instant, no fade (⚠ untested)
        WriteSound(o, c);
        c[DS.OutLightbarR] = o.LightbarR;
        c[DS.OutLightbarG] = o.LightbarG;
        c[DS.OutLightbarB] = o.LightbarB;
    }
}
