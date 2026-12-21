// DualShock 4 report descriptor and HID layout ported from DSZ
// (github.com/MaximumFreak/dsz, crates/dsz/src/virt/usbip/descriptors.rs), rewritten for SenseBridge.
//
// MIT License — Copyright (c) 2026 DSZ contributors
// Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated
// documentation files (the "Software"), to deal in the Software without restriction, including without limitation
// the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and
// to permit persons to whom the Software is furnished to do so, subject to the following conditions:
// The above copyright notice and this permission notice shall be included in all copies or substantial portions of
// the Software.
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO
// THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF
// CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS
// IN THE SOFTWARE.

using System.Globalization;
using SenseBridge.Protocol;

namespace SenseBridge.Virtual.UsbIp;

/// <summary>
/// A wired DualShock 4 (054C:05C4) as a plain HID game pad (SPEC §10.2): one interface, interrupt IN 0x84 and OUT
/// 0x03, a report descriptor with report 1 in, 5 out and the feature reports games and Steam read. Windows binds its
/// HID driver; games that know the DualShock 4 see one.
/// </summary>
public sealed class DualShock4Device : VirtualUsbDevice
{
    private static readonly byte[] DeviceDescriptor =
    [
        0x12, 0x01, 0x00, 0x02, // USB 2.0
        0x00, 0x00, 0x00, 0x40, // class per interface, EP0 64 bytes
        0x4C, 0x05, 0xC4, 0x05, // 054C:05C4
        0x00, 0x01,             // bcdDevice 1.00
        0x01, 0x02, 0x03, 0x01, // strings: manufacturer, product, serial; one configuration
    ];

    private static readonly byte[] ReportDescriptor =
    [
        0x05, 0x01, 0x09, 0x05, 0xA1, 0x01,                                                 // Generic Desktop, Game Pad
        0x85, 0x01,                                                                         // report 1
        0x09, 0x30, 0x09, 0x31, 0x09, 0x32, 0x09, 0x35,                                     // X Y Z Rz: sticks
        0x15, 0x00, 0x26, 0xFF, 0x00, 0x75, 0x08, 0x95, 0x04, 0x81, 0x02,
        0x09, 0x39, 0x15, 0x00, 0x25, 0x07, 0x35, 0x00, 0x46, 0x3B, 0x01, 0x65, 0x14,       // hat
        0x75, 0x04, 0x95, 0x01, 0x81, 0x42,
        0x65, 0x00,
        0x05, 0x09, 0x19, 0x01, 0x29, 0x0E, 0x15, 0x00, 0x25, 0x01,                         // 14 buttons
        0x75, 0x01, 0x95, 0x0E, 0x81, 0x02,
        0x06, 0x00, 0xFF, 0x09, 0x20, 0x75, 0x06, 0x95, 0x01, 0x15, 0x00, 0x25, 0x7F, 0x81, 0x02, // counter
        0x05, 0x01, 0x09, 0x33, 0x09, 0x34, 0x15, 0x00, 0x26, 0xFF, 0x00,                   // Rx Ry: triggers
        0x75, 0x08, 0x95, 0x02, 0x81, 0x02,
        0x06, 0x00, 0xFF, 0x09, 0x21, 0x95, 0x36, 0x81, 0x02,                               // motion, battery, touch
        0x85, 0x05, 0x09, 0x22, 0x95, 0x1F, 0x91, 0x02,                                     // output 5: rumble, lightbar
        0x85, 0x02, 0x09, 0x24, 0x95, 0x24, 0xB1, 0x02,                                     // feature 2: IMU calibration
        0x85, 0x12, 0x09, 0x26, 0x95, 0x0F, 0xB1, 0x02,                                     // feature 0x12: pairing
        0x85, 0x81, 0x09, 0x27, 0x95, 0x06, 0xB1, 0x02,                                     // feature 0x81: MAC
        0x85, 0xA3, 0x09, 0x28, 0x95, 0x30, 0xB1, 0x02,                                     // feature 0xA3: firmware
        0xC0,
    ];

    private static readonly byte[] HidDescriptor =
        [0x09, 0x21, 0x11, 0x01, 0x00, 0x01, 0x22, (byte)ReportDescriptor.Length, (byte)(ReportDescriptor.Length >> 8)];

    private static readonly byte[] ConfigurationDescriptor = BuildConfiguration();

    private readonly SensorCalibration _calibration;
    private readonly byte[] _mac;
    private readonly byte[] _serial;
    private readonly Lock _gate = new();
    private readonly byte[] _latest = new byte[Ds4Report.InputLength];
    private byte _idle;

    /// <param name="number">1–8, makes the MAC and serial unique per virtual pad.</param>
    /// <param name="calibration">The real controller's motion calibration, passed on in feature report 2.</param>
    public DualShock4Device(int number, in SensorCalibration calibration)
    {
        _calibration = calibration;
        _mac = VirtualIds.Ds4Mac(number);
        _serial = StringDescriptor(Convert.ToHexString(_mac).ToLower(CultureInfo.InvariantCulture));
        _latest[0] = 0x01;
    }

    public override string Name => "DualShock 4";
    public override ushort VendorId => 0x054C;
    public override ushort ProductId => 0x05C4;
    public override ushort Release => 0x0100;
    public override uint Speed => UsbIpWire.SpeedFull;
    public override byte InterfaceCount => 1;
    public override uint InputEndpoint => 4;  // 0x84
    public override uint OutputEndpoint => 3; // 0x03

    /// <summary>The game wrote output report 5 (by interrupt OUT or SET_REPORT).</summary>
    public event Action<Ds4Output>? Output;

    /// <summary>The latest input report, for GET_REPORT on endpoint 0. Called on the controller's read thread.</summary>
    public void SetLatest(ReadOnlySpan<byte> report)
    {
        lock (_gate) report.CopyTo(_latest);
    }

    public override byte[]? Control(in SetupPacket setup, ReadOnlySpan<byte> outData) => setup.Kind switch
    {
        0 => Standard(setup),
        1 when setup.Recipient == 1 && setup.Index == 0 => Hid(setup, outData),
        _ => null,
    };

    public override void InterruptOut(ReadOnlySpan<byte> data)
    {
        if (Ds4Report.TryParseOutput(data, out var output)) Output?.Invoke(output);
    }

    private byte[]? Standard(in SetupPacket setup) => setup.Request switch
    {
        0x00 => [0, 0],
        0x01 or 0x03 => [],
        0x06 => Descriptor(setup),
        0x08 => [1],
        0x09 or 0x0B => [],
        0x0A => [0],
        _ => null,
    };

    private byte[]? Descriptor(in SetupPacket setup) => (setup.DescriptorType, setup.DescriptorIndex) switch
    {
        (1, _) => DeviceDescriptor,
        (2, _) => ConfigurationDescriptor,
        (3, 0) => Languages,
        (3, 1) => StringDescriptor("Sony Computer Entertainment"),
        (3, 2) => StringDescriptor("Wireless Controller"),
        (3, 3) => _serial,
        (0x21, _) when setup.Recipient == 1 => HidDescriptor,
        (0x22, _) when setup.Recipient == 1 => ReportDescriptor,
        _ => null,
    };

    /// <summary>HID class requests (HID 1.11 §7.2).</summary>
    private byte[]? Hid(in SetupPacket setup, ReadOnlySpan<byte> outData)
    {
        var type = setup.Value >> 8;
        var id = (byte)setup.Value;
        switch (setup.Request)
        {
            case 0x01 when type == 1: // GET_REPORT input
                lock (_gate) return [.. _latest];
            case 0x01 when type == 3: // GET_REPORT feature
                return Ds4Report.Feature(id, _calibration, _mac);
            case 0x09 when type == 2: // SET_REPORT output
                InterruptOut(outData);
                return [];
            case 0x09 when type == 3: // SET_REPORT feature: accepted, ignored
                return [];
            case 0x02: // GET_IDLE
                return [_idle];
            case 0x0A: // SET_IDLE
                _idle = (byte)(setup.Value >> 8);
                return [];
            case 0x03: // GET_PROTOCOL: report
                return [1];
            case 0x0B: // SET_PROTOCOL
                return [];
            default:
                return null;
        }
    }

    private static byte[] BuildConfiguration()
    {
        var c = new List<byte>
        {
            0x09, 0x02, 0x00, 0x00, 0x01, 0x01, 0x00, 0xC0, 0xFA, // configuration, 1 interface, self-powered, 500 mA
            0x09, 0x04, 0x00, 0x00, 0x02, 0x03, 0x00, 0x00, 0x00, // interface 0: HID, 2 endpoints
        };
        c.AddRange(HidDescriptor);
        c.AddRange([0x07, 0x05, 0x84, 0x03, 0x40, 0x00, 0x01]);  // EP 0x84 interrupt IN, 64 bytes, 1 ms
        c.AddRange([0x07, 0x05, 0x03, 0x03, 0x40, 0x00, 0x01]);  // EP 0x03 interrupt OUT, 64 bytes, 1 ms
        c[2] = (byte)c.Count;
        c[3] = (byte)(c.Count >> 8);
        return [.. c];
    }
}
