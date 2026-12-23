using System.Buffers.Binary;
using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using SenseBridge.Protocol;

namespace SenseBridge.Ipc;

/// <summary>
/// Messages between <c>SenseBridge.Host</c> (devices, real time) and <c>SenseBridge.App</c> (window).
/// Frame = uint32 LE payload length, byte <see cref="MessageType"/>, payload. Host and App always ship together,
/// so structs travel as raw bytes; <see cref="MessageType.Hello"/> carries their sizes to catch a mismatch.
/// See ARCHITECTURE.md "Two processes".
/// </summary>
public enum MessageType : byte
{
    // Host → App
    Hello = 1,
    DeviceAdded = 2,
    DeviceRemoved = 3,
    State = 4,
    Output = 5,
    Stats = 6,
    Notice = 7,
    Bluetooth = 8,
    Recording = 9,
    HostPerf = 10,
    Activate = 11,
    HostExiting = 12,

    /// <summary>A controller's emulation changed: I32 id, U8 <see cref="Virtual.EmulationMode"/>, Bool hidden, Str error.</summary>
    Emulation = 13,

    /// <summary>The profile changed: Str base (the user's choice), Str active, Str game exe that made it active or null.</summary>
    Profile = 14,

    /// <summary>A controller's haptics from sound: I32 id, Str status (null while sound plays; see HapticsService).</summary>
    Haptics = 15,

    /// <summary>
    /// While a controller's haptics are open, 10 times a second: I32 id, F64 left peak, F64 right peak (0–1), F64 latency ms,
    /// I64 underruns, Bool sounding (sound drives the actuators now), then 8 × F64 the spectrum's bands (0–1).
    /// </summary>
    HapticsLevels = 16,

    /// <summary>The Mute button muted or unmuted the PC's microphone: Bool muted.</summary>
    Microphone = 17,

    /// <summary>The host saved a profile file (a choice in the tray menu): the window reads the profiles again.</summary>
    ProfilesEdited = 18,

    // App → Host
    SetOutput = 64,
    StartRecording = 65,
    StopRecording = 66,
    SaveDiagnostics = 67,
    RefreshBluetooth = 68,
    PanicRestore = 69,
    SetPerfProbe = 70,
    ReloadSettings = 71,
    Quit = 72,
    SetLighting = 73,

    /// <summary>The user chose a profile: Str id.</summary>
    SetProfile = 75,

    /// <summary>Profile files changed: Bool retry emulation even if its mode is the same.</summary>
    ReloadProfiles = 76,

    /// <summary>A short haptic click for the window's gamepad control: I32 id.</summary>
    UiClick = 77,

    /// <summary>A two-second sweep on a controller's actuators: I32 id.</summary>
    TestHaptics = 78,

    /// <summary>A WAV file played on a controller's actuators: I32 id, Str path.</summary>
    PlayHapticsFile = 79,

    /// <summary>
    /// The user answered a notice that waits for them (see the host's attention codes): Str code, Bool yes.
    /// A <see cref="MessageType.Notice"/> titled "resolved" with the code as text closes such a notice.
    /// </summary>
    NoticeAnswer = 80,

    /// <summary>The window closes to the tray for the first time: the tray icon says SenseBridge keeps running.</summary>
    ShowTrayHint = 81,

    /// <summary>
    /// Bool shown: false while the window is minimised. The host then sends no state, output or levels (events still
    /// go); a new connection counts as shown.
    /// </summary>
    WindowShown = 82,
}

/// <summary>Kinds of <see cref="MessageType.Notice"/>.</summary>
public enum NoticeKind : byte
{
    Info = 0,
    Saved = 1,
    Error = 2,
}

public static class IpcProtocol
{
    public const int Version = 8;
    public const int MaxFrame = 64 * 1024;

    public static string PipeName { get; } = $"SenseBridge.Host.{AppPaths.InstanceName}";

    public static int StateSize => Unsafe.SizeOf<ControllerState>();
    public static int OutputSize => Unsafe.SizeOf<OutputState>();

    public static ReadOnlySpan<byte> AsBytes<T>(ref T value) where T : unmanaged =>
        MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref value, 1));

    public static T FromBytes<T>(ReadOnlySpan<byte> bytes) where T : unmanaged => MemoryMarshal.Read<T>(bytes);
}

/// <summary>Builds one frame in a reusable buffer. Not thread-safe; one writer per instance.</summary>
public sealed class FrameWriter
{
    private readonly byte[] _buffer = new byte[IpcProtocol.MaxFrame];
    private int _pos;

    public FrameWriter Begin(MessageType type)
    {
        _pos = 5;
        _buffer[4] = (byte)type;
        return this;
    }

    public FrameWriter U8(byte v)
    {
        _buffer[_pos++] = v;
        return this;
    }

    public FrameWriter Bool(bool v) => U8(v ? (byte)1 : (byte)0);

    public FrameWriter I32(int v)
    {
        BinaryPrimitives.WriteInt32LittleEndian(_buffer.AsSpan(_pos), v);
        _pos += 4;
        return this;
    }

    public FrameWriter I64(long v)
    {
        BinaryPrimitives.WriteInt64LittleEndian(_buffer.AsSpan(_pos), v);
        _pos += 8;
        return this;
    }

    public FrameWriter F64(double v)
    {
        BinaryPrimitives.WriteDoubleLittleEndian(_buffer.AsSpan(_pos), v);
        _pos += 8;
        return this;
    }

    public FrameWriter Bytes(ReadOnlySpan<byte> data)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(_buffer.AsSpan(_pos), (ushort)data.Length);
        _pos += 2;
        data.CopyTo(_buffer.AsSpan(_pos));
        _pos += data.Length;
        return this;
    }

    public FrameWriter Str(string? s)
    {
        if (s is null) return I32(-1);
        var n = Encoding.UTF8.GetByteCount(s);
        I32(n);
        _pos += Encoding.UTF8.GetBytes(s, _buffer.AsSpan(_pos));
        return this;
    }

    public FrameWriter Struct<T>(ref T value) where T : unmanaged
    {
        var bytes = IpcProtocol.AsBytes(ref value);
        bytes.CopyTo(_buffer.AsSpan(_pos));
        _pos += bytes.Length;
        return this;
    }

    /// <summary>The finished frame (header + payload).</summary>
    public ReadOnlySpan<byte> Frame
    {
        get
        {
            BinaryPrimitives.WriteUInt32LittleEndian(_buffer, (uint)(_pos - 5));
            return _buffer.AsSpan(0, _pos);
        }
    }
}

/// <summary>Reads fields from one received payload, in the order they were written.</summary>
public ref struct FrameReader(ReadOnlySpan<byte> payload)
{
    private readonly ReadOnlySpan<byte> _p = payload;
    private int _pos;

    public byte U8() => _p[_pos++];

    public bool Bool() => U8() != 0;

    public int I32()
    {
        var v = BinaryPrimitives.ReadInt32LittleEndian(_p[_pos..]);
        _pos += 4;
        return v;
    }

    public long I64()
    {
        var v = BinaryPrimitives.ReadInt64LittleEndian(_p[_pos..]);
        _pos += 8;
        return v;
    }

    public double F64()
    {
        var v = BinaryPrimitives.ReadDoubleLittleEndian(_p[_pos..]);
        _pos += 8;
        return v;
    }

    public ReadOnlySpan<byte> Bytes()
    {
        int n = BinaryPrimitives.ReadUInt16LittleEndian(_p[_pos..]);
        _pos += 2;
        var s = _p.Slice(_pos, n);
        _pos += n;
        return s;
    }

    public string? Str()
    {
        var n = I32();
        if (n < 0) return null;
        var s = Encoding.UTF8.GetString(_p.Slice(_pos, n));
        _pos += n;
        return s;
    }

    public T Struct<T>() where T : unmanaged
    {
        var size = Unsafe.SizeOf<T>();
        var v = IpcProtocol.FromBytes<T>(_p.Slice(_pos, size));
        _pos += size;
        return v;
    }
}

/// <summary>
/// Framed I/O over a connected pipe. Reads on one thread; writes are serialized by a lock.
/// The pipe must be opened with <see cref="PipeOptions.Asynchronous"/>: on a synchronous handle Windows serializes
/// a blocking read with every write, and both processes deadlock.
/// </summary>
public sealed class IpcConnection(PipeStream pipe) : IDisposable
{
    private readonly Lock _writeLock = new();
    private readonly byte[] _header = new byte[5];

    public bool IsConnected => pipe.IsConnected;

    /// <summary>Writes a frame built by a <see cref="FrameWriter"/>. Returns false if the other side is gone.</summary>
    public bool Send(ReadOnlySpan<byte> frame)
    {
        lock (_writeLock)
        {
            try
            {
                pipe.Write(frame);
                return true;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException
                                           or OperationCanceledException) // closed from another thread meanwhile
            {
                return false;
            }
        }
    }

    /// <summary>Blocks until a frame arrives. Returns false when the pipe closed.</summary>
    public bool Receive(byte[] payload, out MessageType type, out int length)
    {
        type = 0;
        length = 0;
        if (!ReadExactly(_header)) return false;
        // Compared unsigned: a length of 0x80000000 or more would turn negative as an int and pass the check.
        var raw = BinaryPrimitives.ReadUInt32LittleEndian(_header);
        type = (MessageType)_header[4];
        if (raw > (uint)payload.Length) return false;
        length = (int)raw;
        return ReadExactly(payload.AsSpan(0, length));
    }

    private bool ReadExactly(Span<byte> buffer)
    {
        try
        {
            var read = 0;
            while (read < buffer.Length)
            {
                var n = pipe.Read(buffer[read..]);
                if (n == 0) return false;
                read += n;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException
                                           or OperationCanceledException) // closed from another thread meanwhile
        {
            return false;
        }
    }

    public void Dispose() => pipe.Dispose();
}
