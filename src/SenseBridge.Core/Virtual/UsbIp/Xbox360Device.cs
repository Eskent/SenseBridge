// Xbox 360 descriptor bytes and capability answers ported from DSZ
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

namespace SenseBridge.Virtual.UsbIp;

/// <summary>
/// A wired Xbox 360 controller (045E:028E). Windows binds its in-box <c>xusb22</c> driver to it, so XInput games see
/// a normal Xbox 360 pad (SPEC §10.2). Descriptors and the driver's capability requests as in
/// <c>refs/dsz/crates/dsz/src/virt/usbip/descriptors.rs</c> (MIT, see THIRD_PARTY.md); the capability layout follows
/// Santroller's Xbox 360 notes, as DSZ documents.
/// </summary>
public sealed class Xbox360Device : VirtualUsbDevice
{
    private static readonly byte[] DeviceDescriptor =
    [
        0x12, 0x01, 0x00, 0x02, // USB 2.0
        0xFF, 0xFF, 0xFF, 0x08, // vendor class, EP0 8 bytes
        0x5E, 0x04, 0x8E, 0x02, // 045E:028E
        0x14, 0x01,             // bcdDevice 1.14
        0x01, 0x02, 0x03, 0x01, // strings: manufacturer, product, serial; one configuration
    ];

    private static readonly byte[] ConfigurationDescriptor = BuildConfiguration();

    /// <summary><c>C1 01 wValue 0000</c>: both rumble motors, full range.</summary>
    private static readonly byte[] RumbleCapabilities = [0x00, 0x08, 0x00, 0xFF, 0xFF, 0x00, 0x00, 0x00];

    /// <summary><c>C1 01 wValue 0100</c>: a mask of the input report — every button, both triggers, four 10-bit axes.</summary>
    private static readonly byte[] InputCapabilities =
    [
        0x00, 0x14, 0xFF, 0xF7, 0xFF, 0xFF, 0xC0, 0xFF, 0xC0, 0xFF, 0xC0, 0xFF, 0xC0, 0xFF, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
    ];

    private readonly byte[] _serial;

    public Xbox360Device(int number) => _serial = StringDescriptor($"SBX{number:D4}");

    public override string Name => "Xbox 360 controller";
    public override ushort VendorId => 0x045E;
    public override ushort ProductId => 0x028E;
    public override ushort Release => 0x0114;
    public override uint Speed => UsbIpWire.SpeedFull;
    public override byte InterfaceCount => 1;
    public override uint InputEndpoint => 1;  // 0x81
    public override uint OutputEndpoint => 1; // 0x01

    /// <summary>The game set the motors: large (left, low frequency) and small (right), 0–255.</summary>
    public event Action<byte, byte>? Rumble;

    /// <summary>Windows set the LED ring: the XInput player slot 0–3, or −1.</summary>
    public event Action<int>? Player;

    public override byte[]? Control(in SetupPacket setup, ReadOnlySpan<byte> outData)
    {
        switch (setup.Kind)
        {
            case 0:
                return Standard(setup);
            case 2 when setup.DeviceToHost:
                // The driver asks for capabilities and the serial. Anything else gets zeros of the requested length,
                // which is what a pad without that feature answers.
                var answer = (setup.RequestType, setup.Request, setup.Value) switch
                {
                    (0xC1, 0x01, 0x0000) => RumbleCapabilities,
                    (0xC1, 0x01, 0x0100) => InputCapabilities,
                    _ => [],
                };
                var sized = new byte[setup.Length];
                answer.AsSpan(0, Math.Min(answer.Length, sized.Length)).CopyTo(sized);
                return sized;
            case 2:
                return [];
            default:
                return null;
        }
    }

    public override void InterruptOut(ReadOnlySpan<byte> data)
    {
        if (XusbReport.TryParseRumble(data, out var large, out var small)) Rumble?.Invoke(large, small);
        else if (XusbReport.TryParseLed(data, out var pattern)) Player?.Invoke(XusbReport.PlayerFromLed(pattern));
    }

    private byte[]? Standard(in SetupPacket setup) => setup.Request switch
    {
        0x00 => [0, 0],          // GET_STATUS
        0x01 or 0x03 => [],      // CLEAR_FEATURE, SET_FEATURE
        0x06 => Descriptor(setup),
        0x08 => [1],             // GET_CONFIGURATION
        0x09 or 0x0B => [],      // SET_CONFIGURATION, SET_INTERFACE
        0x0A => [0],             // GET_INTERFACE
        _ => null,
    };

    private byte[]? Descriptor(in SetupPacket setup) => (setup.DescriptorType, setup.DescriptorIndex) switch
    {
        (1, _) => DeviceDescriptor,
        (2, _) => ConfigurationDescriptor,
        (3, 0) => Languages,
        (3, 1) => StringDescriptor("SenseBridge"),
        (3, 2) => StringDescriptor("Controller"),
        (3, 3) => _serial,
        _ => null,
    };

    private static byte[] BuildConfiguration()
    {
        byte[] c =
        [
            0x09, 0x02, 0x00, 0x00, 0x01, 0x01, 0x00, 0xA0, 0xFA,                   // configuration, 1 interface, 500 mA
            0x09, 0x04, 0x00, 0x00, 0x02, 0xFF, 0x5D, 0x01, 0x00,                   // interface 0: FF/5D/01, 2 endpoints
            0x11, 0x21, 0x00, 0x01, 0x01, 0x25, 0x81, 0x14, 0x00, 0x00, 0x00, 0x00, // vendor descriptor the driver reads
            0x13, 0x01, 0x08, 0x00, 0x00,                                           //   for the endpoint layout
            0x07, 0x05, 0x81, 0x03, 0x20, 0x00, 0x01,                               // EP 0x81 interrupt IN, 32 bytes, 1 ms
            0x07, 0x05, 0x01, 0x03, 0x20, 0x00, 0x08,                               // EP 0x01 interrupt OUT, 32 bytes, 8 ms
        ];
        c[2] = (byte)c.Length;
        c[3] = (byte)(c.Length >> 8);
        return c;
    }
}
