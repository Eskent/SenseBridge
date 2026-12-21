using System.Buffers.Binary;
using System.Text;

namespace SenseBridge.Virtual.UsbIp;

/// <summary>
/// USB/IP wire format (Linux <c>Documentation/usb/usbip_protocol.rst</c>; facts as used by
/// <c>refs/dsz/crates/dsz/src/virt/usbip/wire.rs</c>, MIT): the import handshake and the 48-byte URB headers.
/// Everything is big-endian. Span-based, so the input path allocates nothing.
/// </summary>
internal static class UsbIpWire
{
    public const ushort Version = 0x0111;
    public const ushort OpReqImport = 0x8003;
    public const ushort OpRepImport = 0x0003;
    public const ushort OpReqDevList = 0x8005;
    public const ushort OpRepDevList = 0x0005;

    public const uint StatusOk = 0;
    public const uint StatusBusy = 2;
    public const uint StatusNoDevice = 4;

    public const uint CmdSubmit = 1;
    public const uint CmdUnlink = 2;
    public const uint RetSubmit = 3;
    public const uint RetUnlink = 4;

    public const uint DirOut = 0;
    public const uint DirIn = 1;

    public const uint SpeedFull = 2;
    public const uint SpeedHigh = 3;

    public const int OpCommonSize = 8;
    public const int BusIdSize = 32;
    public const int DeviceRecordSize = 312;
    public const int HeaderSize = 48;
    public const int IsoDescriptorSize = 16;

    /// <summary>Linux errno values the client turns into USBD status codes.</summary>
    public const int EPipe = -32;
    public const int EConnReset = -104;

    public static void WriteOpCommon(Span<byte> b, ushort code, uint status)
    {
        BinaryPrimitives.WriteUInt16BigEndian(b, Version);
        BinaryPrimitives.WriteUInt16BigEndian(b[2..], code);
        BinaryPrimitives.WriteUInt32BigEndian(b[4..], status);
    }

    /// <summary><c>struct usbip_usb_device</c> (312 bytes): path, bus id, numbers, ids, one configuration.</summary>
    public static void WriteDeviceRecord(Span<byte> b, string busId, uint devNum, uint speed, ushort vendor, ushort product,
        ushort bcdDevice, byte interfaces)
    {
        b = b[..DeviceRecordSize];
        b.Clear();
        WriteString(b[..256], "/sys/devices/sensebridge/" + busId);
        WriteString(b.Slice(256, BusIdSize), busId);
        BinaryPrimitives.WriteUInt32BigEndian(b[288..], 1); // busnum
        BinaryPrimitives.WriteUInt32BigEndian(b[292..], devNum);
        BinaryPrimitives.WriteUInt32BigEndian(b[296..], speed);
        BinaryPrimitives.WriteUInt16BigEndian(b[300..], vendor);
        BinaryPrimitives.WriteUInt16BigEndian(b[302..], product);
        BinaryPrimitives.WriteUInt16BigEndian(b[304..], bcdDevice);
        // 306..308: device class, subclass, protocol — 0, per interface.
        b[309] = 1; // bConfigurationValue
        b[310] = 1; // bNumConfigurations
        b[311] = interfaces;
    }

    /// <summary>A zero-terminated ASCII string in a fixed field, cut to fit.</summary>
    public static void WriteString(Span<byte> field, string s)
    {
        field.Clear();
        var n = Math.Min(s.Length, field.Length - 1);
        Encoding.ASCII.GetBytes(s.AsSpan(0, n), field);
    }

    public static string ReadString(ReadOnlySpan<byte> field)
    {
        var end = field.IndexOf((byte)0);
        return Encoding.ASCII.GetString(end < 0 ? field : field[..end]);
    }

    /// <summary>One <c>CMD_SUBMIT</c> or <c>CMD_UNLINK</c> header.</summary>
    public readonly struct Command
    {
        public uint Code { get; init; }
        public uint Seq { get; init; }
        public uint Direction { get; init; }
        public uint Endpoint { get; init; }
        public int TransferLength { get; init; }
        public int Packets { get; init; }
        public ulong Setup { get; init; }
        /// <summary>For <c>CMD_UNLINK</c>: the sequence number to cancel.</summary>
        public uint UnlinkSeq { get; init; }

        /// <summary>Bytes of OUT data that follow the header.</summary>
        public int OutLength => Code == CmdSubmit && Direction == DirOut ? TransferLength : 0;

        /// <summary>Bytes of isochronous packet descriptors after the data.</summary>
        public int IsoLength => Code == CmdSubmit && Packets > 0 ? Packets * IsoDescriptorSize : 0;
    }

    public static Command ReadCommand(ReadOnlySpan<byte> h) => new()
    {
        Code = BinaryPrimitives.ReadUInt32BigEndian(h),
        Seq = BinaryPrimitives.ReadUInt32BigEndian(h[4..]),
        Direction = BinaryPrimitives.ReadUInt32BigEndian(h[12..]),
        Endpoint = BinaryPrimitives.ReadUInt32BigEndian(h[16..]),
        TransferLength = BinaryPrimitives.ReadInt32BigEndian(h[24..]),
        Packets = BinaryPrimitives.ReadInt32BigEndian(h[32..]),
        Setup = BinaryPrimitives.ReadUInt64BigEndian(h[40..]),
        UnlinkSeq = BinaryPrimitives.ReadUInt32BigEndian(h[20..]),
    };

    /// <summary>The 8 setup bytes of a control transfer, in wire (little-endian USB) order.</summary>
    public static void SetupBytes(ulong setup, Span<byte> b) => BinaryPrimitives.WriteUInt64BigEndian(b, setup);

    /// <summary><c>RET_SUBMIT</c> header; IN data follows it. No isochronous descriptors (−1 packets).</summary>
    public static void WriteRetSubmit(Span<byte> b, uint seq, int status, int actualLength)
    {
        b = b[..HeaderSize];
        b.Clear();
        BinaryPrimitives.WriteUInt32BigEndian(b, RetSubmit);
        BinaryPrimitives.WriteUInt32BigEndian(b[4..], seq);
        BinaryPrimitives.WriteInt32BigEndian(b[20..], status);
        BinaryPrimitives.WriteInt32BigEndian(b[24..], actualLength);
        BinaryPrimitives.WriteInt32BigEndian(b[32..], -1); // number_of_packets: not isochronous
    }

    /// <summary>
    /// <c>RET_SUBMIT</c> of an isochronous transfer: the header, then IN data packed without gaps, then one 16-byte
    /// descriptor per packet (offset into the host's buffer, its length, the bytes done, status).
    /// </summary>
    public static void WriteRetSubmitIso(Span<byte> b, uint seq, int actualLength, int startFrame, int packets)
    {
        b = b[..HeaderSize];
        b.Clear();
        BinaryPrimitives.WriteUInt32BigEndian(b, RetSubmit);
        BinaryPrimitives.WriteUInt32BigEndian(b[4..], seq);
        BinaryPrimitives.WriteInt32BigEndian(b[24..], actualLength);
        BinaryPrimitives.WriteInt32BigEndian(b[28..], startFrame);
        BinaryPrimitives.WriteInt32BigEndian(b[32..], packets);
    }

    public static void WriteIsoDescriptor(Span<byte> b, int offset, int length, int actual)
    {
        BinaryPrimitives.WriteInt32BigEndian(b, offset);
        BinaryPrimitives.WriteInt32BigEndian(b[4..], length);
        BinaryPrimitives.WriteInt32BigEndian(b[8..], actual);
        BinaryPrimitives.WriteInt32BigEndian(b[12..], 0);
    }

    public static void WriteRetUnlink(Span<byte> b, uint seq, int status)
    {
        b = b[..HeaderSize];
        b.Clear();
        BinaryPrimitives.WriteUInt32BigEndian(b, RetUnlink);
        BinaryPrimitives.WriteUInt32BigEndian(b[4..], seq);
        BinaryPrimitives.WriteInt32BigEndian(b[20..], status);
    }
}
