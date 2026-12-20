using SenseBridge.Protocol;
using SenseBridge.Protocol.DualSense;

namespace SenseBridge.Tests;

/// <summary>Expected bytes are written from the tables in PROTOCOL.md §4, not from the builder code.</summary>
public class DualSenseOutputTests
{
    private static OutputState Sample() => new()
    {
        RumbleLeft = 0x80,
        RumbleRight = 0x40,
        LightbarR = 0x11,
        LightbarG = 0x22,
        LightbarB = 0x33,
        PlayerLeds = 0b00100,
        MuteLed = MuteLed.On,
        LeftTrigger = TriggerEffect.Off,
        RightTrigger = TriggerEffect.Off,
    };

    private static byte[] ExpectedCommon(bool lightbarSetup)
    {
        var c = new byte[47];
        c[0] = 0x0F;  // compat vibration | haptics select | right trigger | left trigger
        c[1] = 0x15;  // mute LED | lightbar | player LEDs
        c[2] = 0x40;  // motor right
        c[3] = 0x80;  // motor left
        c[8] = 0x01;  // mute LED on
        c[10] = 0x05; // right trigger off
        c[21] = 0x05; // left trigger off
        if (lightbarSetup)
        {
            c[38] = 0x02;
            c[41] = 0x02;
        }
        c[43] = 0x04;
        c[44] = 0x11;
        c[45] = 0x22;
        c[46] = 0x33;
        return c;
    }

    [Fact]
    public void UsbReport()
    {
        var p = new DualSenseProtocol(ControllerKind.DualSense, Transport.Usb);
        var report = new byte[p.OutputReportSize];
        p.BuildOutput(Sample(), report);

        Assert.Equal(63, report.Length);
        Assert.Equal(0x02, report[0]);
        Assert.Equal(ExpectedCommon(lightbarSetup: true), report[1..48]);
        Assert.All(report[48..], b => Assert.Equal(0, b));
    }

    [Fact]
    public void BluetoothReportsWithSequenceAndCrc()
    {
        var p = new DualSenseProtocol(ControllerKind.DualSense, Transport.Bluetooth);
        var report = new byte[p.OutputReportSize];

        p.BuildOutput(Sample(), report);
        Assert.Equal(78, report.Length);
        Assert.Equal(0x31, report[0]);
        Assert.Equal(0x00, report[1]);
        Assert.Equal(0x10, report[2]);
        Assert.Equal(ExpectedCommon(lightbarSetup: true), report[3..50]);
        // Reference CRC computed independently: zlib.crc32(b"\xA2" + report[:74]).
        Assert.Equal(0x70A0401Fu, BitConverter.ToUInt32(report, 74));

        p.BuildOutput(Sample(), report);
        p.BuildOutput(Sample(), report);
        Assert.Equal(0x20, report[1]); // seq 2 in the high nibble
        Assert.Equal(ExpectedCommon(lightbarSetup: false), report[3..50]);
        Assert.True(Crc32.Verify(Crc32.OutputSeed, report));
    }

    [Fact]
    public void SecondBluetoothReportStillHasLightbarSetup()
    {
        var p = new DualSenseProtocol(ControllerKind.DualSense, Transport.Bluetooth);
        var report = new byte[p.OutputReportSize];
        p.BuildOutput(Sample(), report);
        p.BuildOutput(Sample(), report);
        Assert.Equal(0x10, report[1]);
        // Second report still has the lightbar setup (two setup reports are sent).
        Assert.Equal(0x02, report[3 + 38]);
    }

    [Fact]
    public void SequenceWrapsAfter16()
    {
        var p = new DualSenseProtocol(ControllerKind.DualSense, Transport.Bluetooth);
        var report = new byte[p.OutputReportSize];
        for (var i = 0; i < 16; i++) p.BuildOutput(Sample(), report);
        p.BuildOutput(Sample(), report);
        Assert.Equal(0x00, report[1]);
    }

    [Fact]
    public void EdgeUsesVibrationV2()
    {
        var p = new DualSenseProtocol(ControllerKind.DualSenseEdge, Transport.Usb);
        var report = new byte[p.OutputReportSize];
        p.BuildOutput(Sample(), report);
        Assert.Equal(0x0E, report[1]);           // no compat-vibration bit
        Assert.Equal(0x04 | 0x02, report[1 + 38]); // vibration v2 | lightbar setup
    }
}
