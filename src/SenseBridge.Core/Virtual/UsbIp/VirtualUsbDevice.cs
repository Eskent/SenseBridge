using System.Buffers.Binary;
using System.Text;

namespace SenseBridge.Virtual.UsbIp;

/// <summary>
/// A USB device that SenseBridge plays itself and serves over USB/IP (<see cref="UsbIpServer"/>): its identity, its
/// answers to control requests on endpoint 0, and what the host writes to its interrupt OUT endpoint. Input reports
/// go the other way through <see cref="UsbIpServer.SubmitInput"/>.
/// </summary>
public abstract class VirtualUsbDevice
{
    public abstract string Name { get; }
    public abstract ushort VendorId { get; }
    public abstract ushort ProductId { get; }

    /// <summary>bcdDevice.</summary>
    public abstract ushort Release { get; }

    /// <summary>USB/IP speed code: 2 full speed, 3 high speed.</summary>
    public abstract uint Speed { get; }

    public abstract byte InterfaceCount { get; }

    /// <summary>Endpoint number (without the direction bit) of the interrupt IN endpoint that carries input reports.</summary>
    public abstract uint InputEndpoint { get; }

    /// <summary>Endpoint number of the interrupt OUT endpoint (rumble, LEDs), or 0 when there is none.</summary>
    public abstract uint OutputEndpoint { get; }

    /// <summary>Answers a control request. Null stalls it. Called on the connection thread; may allocate (rare).</summary>
    public abstract byte[]? Control(in SetupPacket setup, ReadOnlySpan<byte> outData);

    /// <summary>Data the host sent to the interrupt OUT endpoint. Called on the connection thread.</summary>
    public abstract void InterruptOut(ReadOnlySpan<byte> data);

    /// <summary>The device has isochronous endpoints (USB audio): the server keeps their 1 ms packet clock.</summary>
    public virtual bool HasIsochronous => false;

    /// <summary>
    /// Isochronous OUT data (sound from the host) as it arrives, one packet per millisecond, packed one after another
    /// with these lengths. Called on the connection thread.
    /// </summary>
    public virtual void IsochronousOut(uint endpoint, ReadOnlySpan<byte> data, ReadOnlySpan<int> packetLengths)
    {
    }

    /// <summary>
    /// Fills isochronous IN packets (sound to the host) when their time comes: at most <paramref name="packetLengths"/>
    /// bytes each, packed into <paramref name="data"/>, with the bytes written per packet in <paramref name="actual"/>.
    /// Called on the server's clock thread.
    /// </summary>
    public virtual void IsochronousIn(uint endpoint, ReadOnlySpan<int> packetLengths, Span<int> actual, Span<byte> data) => actual.Clear();

    /// <summary>A string descriptor (USB-IF: UTF-16LE with a 2-byte header).</summary>
    protected static byte[] StringDescriptor(string s)
    {
        var d = new byte[2 + s.Length * 2];
        d[0] = (byte)d.Length;
        d[1] = 0x03;
        Encoding.Unicode.GetBytes(s, d.AsSpan(2));
        return d;
    }

    /// <summary>String descriptor 0: the supported language, US English.</summary>
    protected static readonly byte[] Languages = [0x04, 0x03, 0x09, 0x04];
}

/// <summary>The 8-byte setup packet of a control transfer (USB 2.0 §9.3).</summary>
public readonly struct SetupPacket
{
    public SetupPacket(ReadOnlySpan<byte> b)
    {
        RequestType = b[0];
        Request = b[1];
        Value = BinaryPrimitives.ReadUInt16LittleEndian(b[2..]);
        Index = BinaryPrimitives.ReadUInt16LittleEndian(b[4..]);
        Length = BinaryPrimitives.ReadUInt16LittleEndian(b[6..]);
    }

    public byte RequestType { get; }
    public byte Request { get; }
    public ushort Value { get; }
    public ushort Index { get; }
    public ushort Length { get; }

    /// <summary>0 standard, 1 class, 2 vendor.</summary>
    public int Kind => (RequestType >> 5) & 3;

    /// <summary>0 device, 1 interface, 2 endpoint.</summary>
    public int Recipient => RequestType & 0x1F;

    public bool DeviceToHost => (RequestType & 0x80) != 0;

    /// <summary>Descriptor type of a GET_DESCRIPTOR request.</summary>
    public byte DescriptorType => (byte)(Value >> 8);

    public byte DescriptorIndex => (byte)Value;
}
