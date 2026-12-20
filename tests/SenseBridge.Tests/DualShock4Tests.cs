using SenseBridge.Protocol;
using SenseBridge.Protocol.DualShock4;

namespace SenseBridge.Tests;

public class DualShock4Tests
{
    [Fact]
    public void UsbOutput()
    {
        var p = new DualShock4Protocol(Transport.Usb);
        var report = new byte[p.OutputReportSize];
        p.BuildOutput(new OutputState { RumbleLeft = 1, RumbleRight = 2, LightbarR = 3, LightbarG = 4, LightbarB = 5 }, report);
        Assert.Equal(32, report.Length);
        Assert.Equal(new byte[] { 0x05, 0x03, 0x00, 0x00, 2, 1, 3, 4, 5, 0, 0 }, report[..11]);
    }

    [Fact]
    public void BluetoothOutputHasHeaderAndCrc()
    {
        var p = new DualShock4Protocol(Transport.Bluetooth);
        var report = new byte[p.OutputReportSize];
        p.BuildOutput(new OutputState { LightbarG = 0xFF }, report);
        Assert.Equal(78, report.Length);
        Assert.Equal(0x11, report[0]);
        Assert.Equal(0xC4, report[1]);
        Assert.Equal(0x03, report[3]);
        Assert.Equal(0xFF, report[3 + 6]);
        Assert.True(Crc32.Verify(Crc32.OutputSeed, report));
    }

    [Fact]
    public void UsbInputButtonsAndBattery()
    {
        var r = new byte[64];
        r[0] = 0x01;
        r[1 + 4] = 0x48;  // hat released (8) + Circle
        r[1 + 5] = 0x21;  // L1 | Options
        r[1 + 6] = 0x01;  // PS
        r[1 + 7] = 0x33;
        r[1 + 29] = 0x1B; // cable, level 11 → full
        var p = new DualShock4Protocol(Transport.Usb);
        var s = new ControllerState();
        Assert.True(p.TryParseInput(r, ref s));
        Assert.Equal(Buttons.Circle | Buttons.L1 | Buttons.Options | Buttons.PS, s.Buttons);
        Assert.Equal(0x33, s.L2);
        Assert.Equal((ChargingState.Full, (byte)100), (s.Charging, s.BatteryPercent));
    }
}
