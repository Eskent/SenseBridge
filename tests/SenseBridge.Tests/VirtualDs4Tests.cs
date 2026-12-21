using System.Buffers.Binary;
using SenseBridge.Protocol;
using SenseBridge.Protocol.DualSense;
using SenseBridge.Virtual;
using SenseBridge.Virtual.UsbIp;

namespace SenseBridge.Tests;

/// <summary>Phase 4 step B: the virtual DualShock 4 — its reports, feature reports and descriptors.</summary>
public sealed class VirtualDs4Tests
{
    [Theory]
    [InlineData(Buttons.None, 8)]
    [InlineData(Buttons.DpadUp, 0)]
    [InlineData(Buttons.DpadUp | Buttons.DpadRight, 1)]
    [InlineData(Buttons.DpadRight, 2)]
    [InlineData(Buttons.DpadDown | Buttons.DpadRight, 3)]
    [InlineData(Buttons.DpadDown, 4)]
    [InlineData(Buttons.DpadDown | Buttons.DpadLeft, 5)]
    [InlineData(Buttons.DpadLeft, 6)]
    [InlineData(Buttons.DpadUp | Buttons.DpadLeft, 7)]
    public void HatFollowsTheDpad(Buttons dpad, int hat) => Assert.Equal(hat, Ds4Report.Hat(dpad));

    [Fact]
    public void InputReportLayout()
    {
        var s = new ControllerState
        {
            LeftX = 1,
            LeftY = 2,
            RightX = 3,
            RightY = 4,
            L2 = 200,
            R2 = 100,
            Buttons = Buttons.Cross | Buttons.Triangle | Buttons.DpadLeft | Buttons.L1 | Buttons.Create | Buttons.R3 |
                      Buttons.PS | Buttons.Touchpad,
            GyroRawX = -5,
            GyroRawY = 6,
            GyroRawZ = 7,
            AccelRawX = 8192,
            AccelRawY = -1,
            AccelRawZ = 0,
            SensorTimestamp = 16 * 1000,
            BatteryPercent = 73,
            Charging = ChargingState.Charging,
            Touch0 = new TouchPoint { Active = true, Id = 5, X = 1000, Y = 1080 },
            Touch1 = new TouchPoint { Active = false, Id = 2 },
        };
        var r = new byte[Ds4Report.InputLength];
        Ds4Report.WriteInput(s, counter: 9, r);

        Assert.Equal(new byte[] { 0x01, 1, 2, 3, 4 }, r[..5]);
        Assert.Equal(0x06 | 0x20 | 0x80, r[5]);       // hat left, Cross, Triangle
        Assert.Equal(0x01 | 0x10 | 0x80, r[6]);       // L1, Share, R3
        Assert.Equal(0x01 | 0x02 | (9 << 2), r[7]);    // PS, touchpad, counter
        Assert.Equal((200, 100), (r[8], r[9]));
        Assert.Equal(1000, BinaryPrimitives.ReadUInt16LittleEndian(r.AsSpan(10)));
        Assert.Equal(-5, BinaryPrimitives.ReadInt16LittleEndian(r.AsSpan(13)));
        Assert.Equal(8192, BinaryPrimitives.ReadInt16LittleEndian(r.AsSpan(19)));
        Assert.Equal(0x10 | 7, r[30]);                // cable bit while charging, level 7
        Assert.Equal(1, r[33]);
        Assert.Equal(5, r[35]);                        // active: no 0x80 bit
        var x = r[36] | ((r[37] & 0x0F) << 8);
        var y = (r[37] >> 4) | (r[38] << 4);
        Assert.Equal((1000, Ds4Report.TouchHeight), (x, y)); // 1080 rows become 942
        Assert.Equal(0x80 | 2, r[39]);                 // inactive
    }

    [Fact]
    public void BatteryOnBatteryHasNoCableBit()
    {
        var r = new byte[Ds4Report.InputLength];
        Ds4Report.WriteInput(new ControllerState { BatteryPercent = 100, Charging = ChargingState.Discharging }, 0, r);
        Assert.Equal(10, r[30]);
        Ds4Report.WriteInput(new ControllerState { BatteryPercent = 100, Charging = ChargingState.Full }, 0, r);
        Assert.Equal(0x10 | 11, r[30]);
    }

    [Fact]
    public void OutputCarriesRumbleAndLightbar()
    {
        Assert.True(Ds4Report.TryParseOutput([0x05, 0x03, 0x04, 0x00, 0x40, 0xC0, 0x10, 0x20, 0x30, 0, 0], out var o));
        Assert.Equal(new Ds4Output(true, 0xC0, 0x40, true, 0x10, 0x20, 0x30), o);
        Assert.True(Ds4Report.TryParseOutput([0x05, 0x02, 0x04, 0x00, 0x40, 0xC0, 1, 2, 3, 0, 0], out o));
        Assert.False(o.HasRumble);
        Assert.False(Ds4Report.TryParseOutput([0x11, 0x03], out _));
    }

    [Fact]
    public void CalibrationSurvivesTheRoundTrip()
    {
        // A DualSense calibration report (feature 0x05) with plausible values.
        var ds = new byte[41];
        ds[0] = 0x05;
        short[] v = [-3, 5, 2, 8829, -8833, 8858, -8811, 8822, -8836, 540, 540, 8218, -8180, 8241, -8143, 8291, -8094];
        for (var i = 0; i < v.Length; i++) BinaryPrimitives.WriteInt16LittleEndian(ds.AsSpan(1 + 2 * i), v[i]);
        Assert.True(DualSenseProtocol.TryParseCalibration(ds, out var original));

        // The DualShock 4's 0x02 has the same fields in the same order: read it back with the same parser.
        var ds4 = Ds4Report.Calibration(original);
        Assert.Equal(37, ds4.Length);
        var asDualSense = new byte[41];
        ds4.CopyTo(asDualSense, 0);
        asDualSense[0] = 0x05;
        Assert.True(DualSenseProtocol.TryParseCalibration(asDualSense, out var back));

        var raw = new ControllerState { GyroRawX = 1234, GyroRawY = -2000, GyroRawZ = 77, AccelRawX = 8000, AccelRawY = -300, AccelRawZ = 4 };
        var a = raw;
        var b = raw;
        original.Apply(ref a);
        back.Apply(ref b);
        Assert.Equal(a.Gyro, b.Gyro);
        Assert.Equal(a.Accel, b.Accel);
    }

    [Fact]
    public void FeatureReportsCarryTheMacLastByteFirst()
    {
        byte[] mac = [0x02, 0x53, 0x42, 0x00, 0x00, 0x03];
        var pairing = Ds4Report.Feature(0x12, SensorCalibration.Nominal, mac)!;
        Assert.Equal(16, pairing.Length);
        Assert.Equal(new byte[] { 0x12, 0x03, 0x00, 0x00, 0x42, 0x53, 0x02 }, pairing[..7]);
        Assert.Equal(49, Ds4Report.Feature(0xA3, SensorCalibration.Nominal, mac)!.Length);
        Assert.Null(Ds4Report.Feature(0x99, SensorCalibration.Nominal, mac));
    }

    [Fact]
    public void ConfigurationDescriptorsChain()
    {
        var device = new DualShock4Device(1, SensorCalibration.Nominal);
        var config = device.Control(Setup(0x80, 0x06, 0x0200, 0, 512), [])!;
        Assert.Equal(config.Length, config[2] | (config[3] << 8));
        var i = 0;
        while (i < config.Length)
        {
            Assert.True(config[i] >= 2);
            i += config[i];
        }
        Assert.Equal(config.Length, i);

        // The HID descriptor announces exactly the report descriptor's length.
        var report = device.Control(Setup(0x81, 0x06, 0x2200, 0, 512), [])!;
        var hid = device.Control(Setup(0x81, 0x06, 0x2100, 0, 9), [])!;
        Assert.Equal(report.Length, hid[7] | (hid[8] << 8));
    }

    [Fact]
    public void HidRequestsAnswerFeaturesAndTakeOutput()
    {
        var device = new DualShock4Device(2, SensorCalibration.Nominal);
        Ds4Output? got = null;
        device.Output += o => got = o;

        var feature = device.Control(Setup(0xA1, 0x01, 0x0302, 0, 37), [])!;  // GET_REPORT feature 2
        Assert.Equal(0x02, feature[0]);
        Assert.NotNull(device.Control(Setup(0x21, 0x09, 0x0205, 0, 32), [0x05, 0x01, 0, 0, 10, 20, 0, 0, 0])); // SET_REPORT output
        Assert.Equal((20, 10), (got!.Value.Large, got.Value.Small));
        Assert.NotNull(device.Control(Setup(0x21, 0x0A, 0x0000, 0, 0), []));    // SET_IDLE
        Assert.Null(device.Control(Setup(0xA1, 0x01, 0x0399, 0, 8), []));       // unknown feature: stalled
    }

    [Fact]
    public void WritingTheInputReportAllocatesNothing()
    {
        var s = new ControllerState { Buttons = Buttons.Cross | Buttons.DpadUp, Touch0 = new TouchPoint { Active = true, X = 5, Y = 6 } };
        var r = new byte[Ds4Report.InputLength];
        for (var i = 0; i < 100; i++) Ds4Report.WriteInput(s, (byte)i, r);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 10_000; i++) Ds4Report.WriteInput(s, (byte)i, r);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    private static SetupPacket Setup(byte type, byte request, ushort value, ushort index, ushort length)
    {
        Span<byte> b = stackalloc byte[8];
        b[0] = type;
        b[1] = request;
        BinaryPrimitives.WriteUInt16LittleEndian(b[2..], value);
        BinaryPrimitives.WriteUInt16LittleEndian(b[4..], index);
        BinaryPrimitives.WriteUInt16LittleEndian(b[6..], length);
        return new SetupPacket(b);
    }
}
