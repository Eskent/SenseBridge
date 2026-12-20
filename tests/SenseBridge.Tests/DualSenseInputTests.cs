using SenseBridge.Protocol;
using SenseBridge.Protocol.DualSense;

namespace SenseBridge.Tests;

public class DualSenseInputTests
{
    // Synthetic BT 0x31 report built with Python from PROTOCOL.md §3 (CRC via zlib with seed 0xA1).
    private const string BtReportHex =
        "3101807f00ff10f02a2882050000000000640038ff2c010000002000e040e201000003e8431f80000000000000000000000000000000" +
        "1701000000000000000000000000000000000000de33a957";

    [Fact]
    public void ParsesBluetoothFullReport()
    {
        var report = Convert.FromHexString(BtReportHex);
        Assert.Equal(78, report.Length);

        var p = new DualSenseProtocol(ControllerKind.DualSense, Transport.Bluetooth);
        var s = new ControllerState();
        Assert.True(p.TryParseInput(report, ref s));

        Assert.False(s.SimpleMode);
        Assert.Equal(0x80, s.LeftX);
        Assert.Equal(0x7F, s.LeftY);
        Assert.Equal(0x00, s.RightX);
        Assert.Equal(0xFF, s.RightY);
        Assert.Equal(0x10, s.L2);
        Assert.Equal(0xF0, s.R2);
        Assert.Equal(0x2A, s.Sequence);
        Assert.Equal(Buttons.Cross | Buttons.R1 | Buttons.R3 | Buttons.PS | Buttons.Mute, s.Buttons);
        Assert.Equal(100, s.GyroRawX);
        Assert.Equal(-200, s.GyroRawY);
        Assert.Equal(300, s.GyroRawZ);
        Assert.Equal(8192, s.AccelRawY);
        Assert.Equal(1.0f, s.Accel.Y, 3);   // nominal accel scale, 8192 LSB/g
        Assert.Equal(-1.0f, s.Accel.Z, 3);
        Assert.Equal(123456u, s.SensorTimestamp);
        Assert.True(s.Touch0.Active);
        Assert.Equal(3, s.Touch0.Id);
        Assert.Equal(1000, s.Touch0.X);
        Assert.Equal(500, s.Touch0.Y);
        Assert.False(s.Touch1.Active);
        Assert.Equal(ChargingState.Charging, s.Charging);
        Assert.Equal(75, s.BatteryPercent);
        Assert.True(s.HeadphonesConnected);
        Assert.False(s.MicConnected);
    }

    [Fact]
    public void RejectsBluetoothReportWithBadCrc()
    {
        var report = Convert.FromHexString(BtReportHex);
        report[10] ^= 0xFF;
        var p = new DualSenseProtocol(ControllerKind.DualSense, Transport.Bluetooth);
        var s = new ControllerState();
        Assert.False(p.TryParseInput(report, ref s));
    }

    [Fact]
    public void ParsesUsbReportWithSamePayload()
    {
        var bt = Convert.FromHexString(BtReportHex);
        var usb = new byte[64];
        usb[0] = 0x01;
        bt.AsSpan(2, 63).CopyTo(usb.AsSpan(1));

        var p = new DualSenseProtocol(ControllerKind.DualSense, Transport.Usb);
        var s = new ControllerState();
        Assert.True(p.TryParseInput(usb, ref s));
        Assert.Equal(0xF0, s.R2);
        Assert.Equal(1000, s.Touch0.X);
        Assert.Equal(75, s.BatteryPercent);
    }

    [Theory]
    [InlineData(0x0, Buttons.DpadUp)]
    [InlineData(0x3, Buttons.DpadDown | Buttons.DpadRight)]
    [InlineData(0x6, Buttons.DpadLeft)]
    [InlineData(0x8, Buttons.None)]
    public void DecodesHat(int hat, Buttons expected)
    {
        var usb = new byte[64];
        usb[0] = 0x01;
        usb[1 + 7] = (byte)hat;
        var p = new DualSenseProtocol(ControllerKind.DualSense, Transport.Usb);
        var s = new ControllerState();
        Assert.True(p.TryParseInput(usb, ref s));
        Assert.Equal(expected, s.Buttons);
    }

    [Fact]
    public void EdgeButtonsOnlyOnEdge()
    {
        var usb = new byte[64];
        usb[0] = 0x01;
        usb[1 + 7] = 0x08;
        usb[1 + 9] = 0xF0;

        var s = new ControllerState();
        Assert.True(new DualSenseProtocol(ControllerKind.DualSenseEdge, Transport.Usb).TryParseInput(usb, ref s));
        Assert.Equal(Buttons.FnLeft | Buttons.FnRight | Buttons.PaddleLeft | Buttons.PaddleRight, s.Buttons);

        Assert.True(new DualSenseProtocol(ControllerKind.DualSense, Transport.Usb).TryParseInput(usb, ref s));
        Assert.Equal(Buttons.None, s.Buttons);
    }

    [Fact]
    public void BatteryFullAndError()
    {
        var usb = new byte[64];
        usb[0] = 0x01;
        usb[1 + 7] = 0x08;
        var p = new DualSenseProtocol(ControllerKind.DualSense, Transport.Usb);
        var s = new ControllerState();

        usb[1 + 52] = 0x2A;
        Assert.True(p.TryParseInput(usb, ref s));
        Assert.Equal((ChargingState.Full, (byte)100), (s.Charging, s.BatteryPercent));

        usb[1 + 52] = 0x0A; // discharging, level 10 → capped at 100
        Assert.True(p.TryParseInput(usb, ref s));
        Assert.Equal((ChargingState.Discharging, (byte)100), (s.Charging, s.BatteryPercent));

        usb[1 + 52] = 0xB3;
        Assert.True(p.TryParseInput(usb, ref s));
        Assert.Equal(ChargingState.Error, s.Charging);
    }

    [Fact]
    public void CalibrationFormulas()
    {
        // Values chosen so the math is easy to check by hand (PROTOCOL.md §3.7).
        var r = new byte[41];
        r[0] = 0x05;
        void W(int off, short v) => BitConverter.TryWriteBytes(r.AsSpan(off), v);
        W(1, 10); W(3, -5); W(5, 0);         // biases
        W(7, 8000); W(9, -8000);             // pitch plus/minus
        W(11, 8000); W(13, -8000);           // yaw
        W(15, 8000); W(17, -8000);           // roll
        W(19, 500); W(21, 500);              // speed plus/minus → 1000
        W(23, 8192); W(25, -8192);           // acc X
        W(27, 8292); W(29, -8092);           // acc Y, bias 100
        W(31, 8192); W(33, -8192);           // acc Z

        Assert.True(DualSenseProtocol.TryParseCalibration(r, out var cal));
        Assert.Equal(10, cal.GyroX.Bias);
        Assert.Equal(1000 * 1024, cal.GyroX.Numer);
        Assert.Equal(16000, cal.GyroX.Denom);
        Assert.Equal(100, cal.AccelY.Bias);
        Assert.Equal(16384, cal.AccelY.Numer);
        Assert.Equal(16384, cal.AccelY.Denom);

        var s = new ControllerState { GyroRawX = 26, AccelRawY = 8292 };
        cal.Apply(ref s);
        Assert.Equal(1.0f, s.Gyro.X, 3);  // (26-10)*1024000/16000/1024 = 1 deg/s
        Assert.Equal(1.0f, s.Accel.Y, 3); // (8292-100)*16384/16384/8192 = 1 g
    }

    [Fact]
    public void CalibrationWithZeroRangeIsRejected()
    {
        var r = new byte[41];
        r[0] = 0x05;
        Assert.False(DualSenseProtocol.TryParseCalibration(r, out var cal));
        Assert.False(cal.IsCalibrated);
    }
}
