using SenseBridge.Protocol;
using SenseBridge.Protocol.DualSense;
using SenseBridge.Virtual;

namespace SenseBridge.Tests;

/// <summary>The virtual DualSense's reports (SPEC §10.3): input from the real report with mapped controls, output parsed by its flags.</summary>
public sealed class VirtualDualSenseTests
{
    private static byte[] RealUsbReport()
    {
        var r = new byte[64];
        r[0] = 0x01;
        for (var i = 1; i < 64; i++) r[i] = (byte)(i * 7);
        r[8] = 0x08; // hat released, no face buttons
        r[9] = 0x00;
        r[10] = 0x08; // a bit we do not interpret
        return r;
    }

    [Fact]
    public void InputKeepsTheRealReportAndWritesTheMappedControls()
    {
        var raw = RealUsbReport();
        var mapped = new ControllerState
        {
            LeftX = 1,
            LeftY = 2,
            RightX = 3,
            RightY = 4,
            L2 = 5,
            R2 = 6,
            Buttons = Buttons.Circle | Buttons.DpadRight | Buttons.R1 | Buttons.PS | Buttons.PaddleLeft,
        };
        var report = new byte[64];

        DualSenseReport.WriteInput(raw, mapped, 0, report);

        Assert.Equal(new byte[] { 0x01, 1, 2, 3, 4, 5, 6 }, report[..7]);
        Assert.Equal(raw[7], report[7]); // the controller's own counter
        Assert.Equal(0x42, report[8]); // hat east, circle
        Assert.Equal(0x02, report[9]); // R1
        Assert.Equal(0x08 | 0x01 | 0x40, report[10]); // the unknown bit kept, PS, left paddle
        Assert.Equal(raw[11..], report[11..]); // motion, touch, battery and the rest unchanged
    }

    [Fact]
    public void InputParsesBackToTheSameButtons()
    {
        var all = Buttons.Cross | Buttons.Triangle | Buttons.DpadUp | Buttons.DpadLeft | Buttons.L1 | Buttons.L2 | Buttons.Create |
                  Buttons.Options | Buttons.L3 | Buttons.R3 | Buttons.Touchpad | Buttons.Mute;
        var report = new byte[64];
        DualSenseReport.WriteInput(RealUsbReport(), new ControllerState { Buttons = all, L2 = 200 }, 0, report);

        var protocol = new DualSenseProtocol(ControllerKind.DualSense, Transport.Usb);
        var parsed = new ControllerState();
        Assert.True(protocol.TryParseInput(report, ref parsed));
        Assert.Equal(all, parsed.Buttons);
    }

    [Fact]
    public void BluetoothReportsShiftIntoTheUsbLayout()
    {
        var bt = new byte[78];
        bt[0] = 0x31;
        bt[1] = 0x10;
        bt[2 + 20] = 0x5A; // payload byte 20 (inside the gyro)
        var report = new byte[64];
        DualSenseReport.WriteInput(bt, new ControllerState(), 0, report);
        Assert.Equal(0x5A, report[1 + 20]);
    }

    [Fact]
    public void WithoutAFullReportTheStateIsWrittenOut()
    {
        var s = new ControllerState { GyroRawY = -1234, BatteryPercent = 60, Charging = ChargingState.Charging };
        s.Touch0 = new TouchPoint { Active = true, Id = 5, X = 1500, Y = 700 };
        var report = new byte[64];
        DualSenseReport.WriteInput([], s, 9, report);

        var protocol = new DualSenseProtocol(ControllerKind.DualSense, Transport.Usb);
        var parsed = new ControllerState();
        Assert.True(protocol.TryParseInput(report, ref parsed));
        Assert.Equal(-1234, parsed.GyroRawY);
        Assert.Equal((true, 5, 1500, 700), (parsed.Touch0.Active, (int)parsed.Touch0.Id, (int)parsed.Touch0.X, (int)parsed.Touch0.Y));
        Assert.Equal(ChargingState.Charging, parsed.Charging);
        Assert.Equal(9, parsed.Sequence);
    }

    [Fact]
    public void OutputTakesOnlyWhatItsFlagsMark()
    {
        var r = new byte[48];
        r[0] = 0x02;
        r[1] = 0x04 | 0x01; // right trigger, compatible vibration
        r[2] = 0x04; // lightbar
        r[3] = 30; // right (small) motor
        r[4] = 200; // left (large) motor
        r[11] = 0x25; // right trigger: weapon
        r[22] = 0x26; // left trigger, not flagged
        (r[45], r[46], r[47]) = (1, 2, 3);
        r[44] = 0x1F; // player LEDs, not flagged

        Assert.True(DualSenseReport.TryParseOutput(r, out var o));
        Assert.True(o.HasRumble);
        Assert.Equal((200, 30), (o.RumbleLeft, o.RumbleRight));
        Assert.True(o.HasRightTrigger);
        Assert.Equal(0x25, o.RightTrigger[0]);
        Assert.False(o.HasLeftTrigger);
        Assert.True(o.HasLightbar);
        Assert.Equal((1, 2, 3), (o.LightbarR, o.LightbarG, o.LightbarB));
        Assert.False(o.HasPlayerLeds);
        Assert.False(DualSenseReport.TryParseOutput(new byte[10], out _));
    }

    [Fact]
    public void VirtualDualSenseSerialsAreOurs()
    {
        Assert.Equal("SBV2", VirtualIds.DualSenseSerial(2));
        Assert.True(VirtualIds.IsOurs("SBV2"));
        Assert.False(VirtualIds.IsOurs("ABC"));
    }
}
