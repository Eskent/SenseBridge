using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using SenseBridge.Threading;
using Serilog;

namespace SenseBridge.Virtual.UsbIp;

/// <summary>
/// Serves one <see cref="VirtualUsbDevice"/> over USB/IP on 127.0.0.1 (ARCHITECTURE.md "Virtual devices"). The
/// usbip-win2 driver connects after a plug-in request (<see cref="UsbIpWin2.Attach"/>), imports the device by bus id
/// and then sends URBs, which this class answers itself.
/// <para>
/// Input: interrupt IN requests wait in a small queue; <see cref="SubmitInput"/> completes the oldest one with the new
/// report at once, or keeps the report for the next request. Like a real Xbox 360 pad, a report goes out only when
/// it changed. The input path allocates nothing.
/// </para>
/// <para>
/// One connection at a time. A second import while one is served is refused at once: usbip-win2 waits for the
/// import reply without a timeout and takes no other attach meanwhile (as DSZ notes), so it must never be left
/// unanswered.
/// </para>
/// <para>
/// Only the driver gets in: its socket belongs to the System process (usbip-win2 connects from a kernel work item;
/// measured with 0.9.8.1). Any other local program is closed before it reads a byte. The bus id is random, the device
/// list is empty, the handshake has one second, and a driver that stops reading is dropped after half a second, so
/// the input path and exit never wait on it. Every length in a URB is checked; a bad one ends only that connection.
/// </para>
/// <para>
/// Isochronous transfers (USB audio) run on a clock: a URB of N one-millisecond packets is completed N ms after the
/// previous one ended, so Windows' audio engine keeps real time. A queue that ran dry briefly is made up instead of
/// losing sound; after a longer pause the clock starts again (the approach of DSZ's <c>IsoClock</c>, MIT).
/// </para>
/// </summary>
public sealed class UsbIpServer : IDisposable
{
    private const int PendingCapacity = 32;
    private const int MaxTransfer = 1 << 20;
    private const int MaxPackets = 1024;
    private const int MaxQueuedIso = 256;
    private const int HandshakeMs = 1000;
    private const int SendTimeoutMs = 500;

    /// <summary>The process that owns usbip-win2's connection.</summary>
    public const int SystemProcessId = 4;

    private readonly VirtualUsbDevice _device;
    private readonly int _devNum;
    private readonly TcpListener _listener;
    private readonly Thread _acceptThread;
    private readonly Func<IPEndPoint, IPEndPoint, int?> _ownerOf;
    private readonly Lock _gate = new();
    private int _refused;

    // Guarded by _gate; Dispose closes _connection without it.
    private NetworkStream? _stream;
    private TcpClient? _connection;
    private readonly uint[] _pending = new uint[PendingCapacity];
    private int _pendingHead, _pendingCount;
    private readonly byte[] _latest = new byte[64];
    private int _latestLength;
    private bool _fresh;
    private readonly byte[] _sendInput = new byte[UsbIpWire.HeaderSize + 64];
    private byte[] _sendReply = new byte[UsbIpWire.HeaderSize + 256];

    private volatile bool _disposed;
    private Thread? _sessionThread;
    private Thread? _clockThread;

    /// <summary>Made-up time limit: longer gaps restart the clock (DSZ issue 49: Windows queues 10–20 ms).</summary>
    private static readonly long MakeUpTicks = Stopwatch.Frequency / 4;
    private static readonly long MsTicks = Stopwatch.Frequency / 1000;

    /// <summary>An isochronous URB waiting for its packets' time.</summary>
    private sealed class IsoUrb
    {
        public uint Seq;
        public uint Endpoint;
        public bool In;
        public int Packets;
        public int[] Lengths = [];
        public int[] Offsets = [];
        public long Due;
        public int StartFrame;
    }

    /// <summary>One direction's queue and where its next window starts.</summary>
    private sealed class IsoQueue
    {
        public readonly List<IsoUrb> Urbs = [];
        public long Cursor;
    }

    // Guarded by _gate.
    private readonly IsoQueue _isoOut = new(), _isoIn = new();
    private readonly long _epoch = Stopwatch.GetTimestamp();
    private byte[] _sendIso = new byte[UsbIpWire.HeaderSize + 4096];
    private readonly AutoResetEvent _isoWake = new(false);

    /// <summary>Isochronous URBs completed, made up after a short gap, and clock restarts (diagnostics, any thread).</summary>
    public (long Completed, long MadeUp, long Restarts) IsoStats => (Interlocked.Read(ref _isoCompleted), Interlocked.Read(ref _isoMadeUp),
        Interlocked.Read(ref _isoRestarts));

    private long _isoCompleted, _isoMadeUp, _isoRestarts;

    /// <param name="device">The device served.</param>
    /// <param name="busId">The bus id the driver imports (<see cref="NewBusId"/>).</param>
    /// <param name="devNum">The device number in its record.</param>
    /// <param name="ownerOf">Finds the process that opened a loopback connection; tests stand in for the driver.</param>
    public UsbIpServer(VirtualUsbDevice device, string busId, int devNum, Func<IPEndPoint, IPEndPoint, int?>? ownerOf = null)
    {
        _device = device;
        BusId = busId;
        _devNum = devNum;
        _ownerOf = ownerOf ?? TcpOwner.ProcessOf;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = $"SB usbip accept {busId}" };
        _acceptThread.Start();
    }

    public string BusId { get; }

    /// <summary>A bus id like "47-3.12.5.9" that no other program can guess and ask for.</summary>
    public static string NewBusId()
    {
        static int Port() => RandomNumberGenerator.GetInt32(1, 16);
        return string.Create(CultureInfo.InvariantCulture, $"{RandomNumberGenerator.GetInt32(10, 100)}-{Port()}.{Port()}.{Port()}.{Port()}");
    }

    /// <summary>The loopback port the driver connects to.</summary>
    public int Port { get; }

    /// <summary>A driver connection is being served (the device is attached).</summary>
    public bool Connected
    {
        get
        {
            lock (_gate) return _stream is not null;
        }
    }

    /// <summary>Raised when the driver's connection ends (device unplugged, driver gone). On the connection thread.</summary>
    public event Action? Disconnected;

    /// <summary>
    /// A new input report (at most 64 bytes). Completes the oldest waiting interrupt IN request, or keeps the report
    /// for the next one. Called on the controller's read thread: no allocations, never throws.
    /// </summary>
    public void SubmitInput(ReadOnlySpan<byte> report)
    {
        lock (_gate)
        {
            report.CopyTo(_latest);
            _latestLength = report.Length;
            if (_stream is not null && _pendingCount > 0) CompleteInput();
            else _fresh = true;
        }
    }

    // ── Accepting ────────────────────────────────────────────────────────────

    /// <summary>The connection was opened by the System process, as usbip-win2's is. Others are logged and refused.</summary>
    private bool FromDriver(TcpClient client)
    {
        var pid = OwnerOf(client);
        if (pid is null)
        {
            // Not found at all (the table changed under the read): one more look before the driver is turned away.
            Thread.Sleep(10);
            pid = OwnerOf(client);
        }
        if (pid == SystemProcessId) return true;
        // The first refusal is worth a warning (and the process's name); a program that keeps trying must not fill the
        // log or keep this thread busy.
        if (_refused++ == 0)
            Log.Warning("Virtual {Device}: refused a connection from process {Pid} ({Name})", _device.Name,
                pid?.ToString(CultureInfo.InvariantCulture) ?? "?", ProcessName(pid));
        else Log.Debug("Virtual {Device}: refused a connection from process {Pid}", _device.Name, pid);
        return false;
    }

    private int? OwnerOf(TcpClient client)
    {
        try
        {
            return client.Client.LocalEndPoint is IPEndPoint local && client.Client.RemoteEndPoint is IPEndPoint remote
                ? _ownerOf(local, remote)
                : null;
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Log.Debug(ex, "Virtual {Device}: connection owner unknown", _device.Name);
            return null;
        }
    }

    private static string ProcessName(int? pid)
    {
        if (pid is not { } id) return "?";
        try
        {
            using var process = Process.GetProcessById(id);
            return process.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return "gone";
        }
    }

    private void AcceptLoop()
    {
        while (!_disposed)
        {
            TcpClient client;
            try
            {
                client = _listener.AcceptTcpClient();
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
            {
                if (!_disposed) Log.Warning(ex, "Virtual {Device}: accept failed", _device.Name);
                return;
            }
            if (!FromDriver(client))
            {
                client.Dispose();
                continue;
            }
            // Aside from this loop, so a connection that says nothing never holds up the next one. A thread of its own: with
            // few processors one silent connection would keep the shared pool busy and the driver waiting. Only the driver
            // gets here, so there are never many.
            new Thread(() => HandshakeOrClose(client)) { IsBackground = true, Name = $"SB usbip handshake {BusId}" }.Start();
        }
    }

    private void HandshakeOrClose(TcpClient client)
    {
        try
        {
            if (!Handshake(client)) client.Dispose();
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Virtual {Device}: handshake failed", _device.Name);
            client.Dispose();
        }
    }

    /// <summary>An import of our bus id starts a session; anything else is answered and closed.</summary>
    private bool Handshake(TcpClient client)
    {
        client.NoDelay = true;
        client.Client.SendTimeout = SendTimeoutMs;
        var stream = client.GetStream();
        var deadline = Environment.TickCount64 + HandshakeMs;
        Span<byte> op = stackalloc byte[UsbIpWire.OpCommonSize];
        ReadBy(stream, op, deadline);
        var code = (ushort)((op[2] << 8) | op[3]);
        if (code == UsbIpWire.OpReqDevList)
        {
            // An empty list: the bus id is never told to whoever asks.
            Span<byte> empty = stackalloc byte[UsbIpWire.OpCommonSize + 4];
            empty.Clear();
            UsbIpWire.WriteOpCommon(empty, UsbIpWire.OpRepDevList, UsbIpWire.StatusOk);
            stream.Write(empty);
            return false;
        }
        if (code != UsbIpWire.OpReqImport) return false;

        Span<byte> busId = stackalloc byte[UsbIpWire.BusIdSize];
        ReadBy(stream, busId, deadline);
        var wanted = UsbIpWire.ReadString(busId);
        Span<byte> refusal = stackalloc byte[UsbIpWire.OpCommonSize];
        if (wanted != BusId)
        {
            UsbIpWire.WriteOpCommon(refusal, UsbIpWire.OpRepImport, UsbIpWire.StatusNoDevice);
            stream.Write(refusal);
            return false;
        }

        lock (_gate)
        {
            if (_stream is not null || _disposed)
            {
                Log.Warning("Virtual {Device}: refused a second attach", _device.Name);
                UsbIpWire.WriteOpCommon(refusal, UsbIpWire.OpRepImport, UsbIpWire.StatusBusy);
                stream.Write(refusal);
                return false;
            }
            var reply = new byte[UsbIpWire.OpCommonSize + UsbIpWire.DeviceRecordSize];
            UsbIpWire.WriteOpCommon(reply, UsbIpWire.OpRepImport, UsbIpWire.StatusOk);
            WriteRecord(reply.AsSpan(UsbIpWire.OpCommonSize));
            stream.Write(reply);
            stream.ReadTimeout = Timeout.Infinite;
            _stream = stream;
            _connection = client;
            _pendingHead = _pendingCount = 0;
            _fresh = _latestLength > 0;
            Log.Information("Virtual {Device} attached as {BusId}", _device.Name, BusId);
            // Started inside the gate: Dispose takes it before it joins them, so it never meets a thread that has not
            // started, and none starts after it.
            _sessionThread = new Thread(() => Session(client, stream))
            {
                IsBackground = true,
                Name = $"SB usbip {BusId}",
                Priority = ThreadPriority.AboveNormal,
            };
            _sessionThread.Start();
            if (_device.HasIsochronous && _clockThread is null)
            {
                _clockThread = new Thread(IsoClock) { IsBackground = true, Name = $"SB usbip clock {BusId}", Priority = ThreadPriority.Highest };
                _clockThread.Start();
            }
        }
        return true;
    }

    /// <summary>Fills <paramref name="buffer"/> before the deadline, or throws.</summary>
    private static void ReadBy(NetworkStream stream, Span<byte> buffer, long deadline)
    {
        while (!buffer.IsEmpty)
        {
            var left = deadline - Environment.TickCount64;
            if (left <= 0) throw new TimeoutException("USB/IP handshake took too long");
            stream.ReadTimeout = (int)left;
            var n = stream.Read(buffer);
            if (n == 0) throw new EndOfStreamException();
            buffer = buffer[n..];
        }
    }

    private void WriteRecord(Span<byte> b) =>
        UsbIpWire.WriteDeviceRecord(b, BusId, (uint)_devNum, _device.Speed, _device.VendorId, _device.ProductId,
            _device.Release, _device.InterfaceCount);

    // ── Serving ──────────────────────────────────────────────────────────────

    private void Session(TcpClient client, NetworkStream stream)
    {
        var header = new byte[UsbIpWire.HeaderSize];
        var outData = new byte[4096];
        var isoDescriptors = new byte[64 * UsbIpWire.IsoDescriptorSize];
        try
        {
            while (!_disposed)
            {
                stream.ReadExactly(header);
                var cmd = UsbIpWire.ReadCommand(header);
                if (cmd.Code == UsbIpWire.CmdUnlink)
                {
                    Unlink(cmd);
                    continue;
                }
                if (cmd.Code != UsbIpWire.CmdSubmit) throw new InvalidDataException($"USB/IP command {cmd.Code}");
                if (cmd.TransferLength is < 0 or > MaxTransfer || cmd.Packets > MaxPackets)
                    throw new InvalidDataException("USB/IP transfer too large");
                if (cmd.IsoLength > 0 && !_device.HasIsochronous)
                    throw new InvalidDataException("USB/IP isochronous transfer to a device without one");

                if (cmd.OutLength > outData.Length) outData = new byte[cmd.OutLength];
                var data = outData.AsSpan(0, cmd.OutLength);
                stream.ReadExactly(data);
                if (cmd.IsoLength > 0)
                {
                    if (cmd.IsoLength > isoDescriptors.Length) isoDescriptors = new byte[cmd.IsoLength];
                    stream.ReadExactly(isoDescriptors.AsSpan(0, cmd.IsoLength));
                    CheckPackets(cmd.TransferLength, isoDescriptors.AsSpan(0, cmd.IsoLength));
                    Isochronous(cmd, data, isoDescriptors.AsSpan(0, cmd.IsoLength));
                    continue;
                }

                if (cmd.Endpoint == 0) Control(cmd, data);
                else if (cmd.Endpoint == _device.InputEndpoint && cmd.Direction == UsbIpWire.DirIn) QueueInput(cmd.Seq);
                else if (cmd.Endpoint == _device.OutputEndpoint && cmd.Direction == UsbIpWire.DirOut)
                {
                    _device.InterruptOut(data);
                    Reply(cmd.Seq, 0, cmd.TransferLength, []);
                }
                else Reply(cmd.Seq, UsbIpWire.EPipe, 0, []);
            }
        }
        catch (Exception ex)
        {
            // Whatever the driver sends or the device does, only this connection ends.
            if (_disposed)
            {
            }
            else if (ex is IOException or SocketException or ObjectDisposedException or InvalidDataException or EndOfStreamException)
                Log.Information("Virtual {Device} detached ({Reason})", _device.Name, ex.Message);
            else Log.Error(ex, "Virtual {Device}: the connection failed and was closed", _device.Name);
        }
        finally
        {
            lock (_gate)
            {
                _stream = null;
                _connection = null;
                ClearIso(_isoOut);
                ClearIso(_isoIn);
            }
            client.Dispose();
            if (!_disposed) Disconnected?.Invoke();
        }
    }

    // ── Isochronous ──────────────────────────────────────────────────────────

    /// <summary>Every packet lies inside its transfer, and together they fit in it; otherwise the URB is refused.</summary>
    internal static void CheckPackets(int transferLength, ReadOnlySpan<byte> descriptors)
    {
        long sum = 0;
        for (var at = 0; at + UsbIpWire.IsoDescriptorSize <= descriptors.Length; at += UsbIpWire.IsoDescriptorSize)
        {
            var offset = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(descriptors[at..]);
            var length = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(descriptors[(at + 4)..]);
            if (offset < 0 || length < 0 || (long)offset + length > transferLength)
                throw new InvalidDataException("USB/IP isochronous packet outside its transfer");
            sum += length;
        }
        if (sum > transferLength) throw new InvalidDataException("USB/IP isochronous packets longer than their transfer");
    }

    /// <summary>An isochronous URB: OUT data goes to the device at once; the URB completes when its time has passed.</summary>
    private void Isochronous(in UsbIpWire.Command cmd, ReadOnlySpan<byte> data, ReadOnlySpan<byte> descriptors)
    {
        var n = cmd.Packets;
        var urb = new IsoUrb
        {
            Seq = cmd.Seq,
            Endpoint = cmd.Endpoint,
            In = cmd.Direction == UsbIpWire.DirIn,
            Packets = n,
            Lengths = ArrayPool<int>.Shared.Rent(n),
            Offsets = ArrayPool<int>.Shared.Rent(n),
        };
        for (var i = 0; i < n; i++)
        {
            var d = descriptors.Slice(i * UsbIpWire.IsoDescriptorSize, UsbIpWire.IsoDescriptorSize);
            urb.Offsets[i] = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(d);
            urb.Lengths[i] = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(d[4..]);
        }
        if (!urb.In) _device.IsochronousOut(cmd.Endpoint, data, urb.Lengths.AsSpan(0, n));

        lock (_gate)
        {
            var queue = urb.In ? _isoIn : _isoOut;
            if (queue.Urbs.Count >= MaxQueuedIso)
            {
                Release(urb);
                throw new InvalidDataException("USB/IP isochronous queue full");
            }
            var now = Stopwatch.GetTimestamp();
            long start;
            if (queue.Cursor != 0 && queue.Cursor + MsTicks >= now) start = queue.Cursor;
            else if (queue.Cursor != 0 && queue.Cursor + MakeUpTicks >= now)
            {
                start = queue.Cursor;
                Interlocked.Increment(ref _isoMadeUp);
            }
            else
            {
                if (queue.Cursor != 0) Interlocked.Increment(ref _isoRestarts);
                start = now;
            }
            urb.Due = start + MsTicks * Math.Max(1, n);
            urb.StartFrame = (int)((start - _epoch) / MsTicks);
            queue.Cursor = urb.Due;
            queue.Urbs.Add(urb);
        }
        _isoWake.Set();
    }

    /// <summary>Completes isochronous URBs when their time comes; sleeps until the next one is due.</summary>
    private void IsoClock()
    {
        using var timer = new HighResolutionTimer();
        var actual = new int[64];
        var inData = new byte[64 * 1024];
        while (!_disposed)
        {
            long next = 0;
            try
            {
                lock (_gate)
                {
                    var now = Stopwatch.GetTimestamp();
                    next = Drain(_isoOut, now, actual, inData);
                    var nextIn = Drain(_isoIn, now, actual, inData);
                    if (nextIn != 0 && (next == 0 || nextIn < next)) next = nextIn;
                }
            }
            catch (Exception ex)
            {
                // A packet the device cannot take ends the connection, never the clock or the process.
                Log.Error(ex, "Virtual {Device}: an isochronous transfer failed; connection closed", _device.Name);
                lock (_gate)
                {
                    ClearIso(_isoOut);
                    ClearIso(_isoIn);
                    _connection?.Dispose();
                }
            }
            if (_disposed) break;
            if (next == 0) _isoWake.WaitOne(50);
            else
            {
                var ms = (next - Stopwatch.GetTimestamp()) * 1000.0 / Stopwatch.Frequency;
                if (ms > 0) timer.Wait(Math.Min(ms, 20));
            }
        }
    }

    /// <summary>Completes every due URB of one queue. Returns when the next one is due, or 0. Caller holds the gate.</summary>
    private long Drain(IsoQueue queue, long now, int[] actual, byte[] inData)
    {
        while (queue.Urbs.Count > 0 && queue.Urbs[0].Due <= now)
        {
            var urb = queue.Urbs[0];
            queue.Urbs.RemoveAt(0);
            if (queue.Urbs.Count == 0 && queue.Cursor <= now) queue.Cursor = 0;
            CompleteIso(urb, actual, inData);
        }
        return queue.Urbs.Count > 0 ? queue.Urbs[0].Due : 0;
    }

    private void CompleteIso(IsoUrb urb, int[] actual, byte[] inData)
    {
        try
        {
            CompleteIsoCore(urb, actual, inData);
        }
        finally
        {
            Release(urb);
        }
    }

    private void CompleteIsoCore(IsoUrb urb, int[] actual, byte[] inData)
    {
        var n = urb.Packets;
        if (actual.Length < n) actual = new int[n];
        var dataLength = 0;
        if (urb.In)
        {
            var room = 0;
            for (var i = 0; i < n; i++) room += urb.Lengths[i];
            if (room > inData.Length) inData = new byte[room];
            _device.IsochronousIn(urb.Endpoint, urb.Lengths.AsSpan(0, n), actual.AsSpan(0, n), inData);
            for (var i = 0; i < n; i++) dataLength += actual[i];
        }
        else
        {
            for (var i = 0; i < n; i++) actual[i] = urb.Lengths[i];
        }
        var total = 0;
        for (var i = 0; i < n; i++) total += actual[i];
        var size = UsbIpWire.HeaderSize + dataLength + n * UsbIpWire.IsoDescriptorSize;
        if (size > _sendIso.Length) _sendIso = new byte[size];
        UsbIpWire.WriteRetSubmitIso(_sendIso, urb.Seq, total, urb.StartFrame, n);
        if (dataLength > 0) inData.AsSpan(0, dataLength).CopyTo(_sendIso.AsSpan(UsbIpWire.HeaderSize));
        var at = UsbIpWire.HeaderSize + dataLength;
        for (var i = 0; i < n; i++, at += UsbIpWire.IsoDescriptorSize)
            UsbIpWire.WriteIsoDescriptor(_sendIso.AsSpan(at), urb.Offsets[i], urb.Lengths[i], actual[i]);
        Interlocked.Increment(ref _isoCompleted);
        Send(_sendIso.AsSpan(0, size));
    }

    private static void Release(IsoUrb urb)
    {
        if (urb.Lengths.Length == 0) return; // released already
        ArrayPool<int>.Shared.Return(urb.Lengths);
        ArrayPool<int>.Shared.Return(urb.Offsets);
        urb.Lengths = urb.Offsets = [];
    }

    private static void ClearIso(IsoQueue queue)
    {
        foreach (var urb in queue.Urbs) Release(urb);
        queue.Urbs.Clear();
        queue.Cursor = 0;
    }

    private void Control(in UsbIpWire.Command cmd, ReadOnlySpan<byte> outData)
    {
        Span<byte> raw = stackalloc byte[8];
        UsbIpWire.SetupBytes(cmd.Setup, raw);
        var setup = new SetupPacket(raw);
        var answer = _device.Control(setup, outData);
        if (answer is null)
        {
            Log.Debug("Virtual {Device}: stalled control {Type:X2} {Request:X2} {Value:X4} {Index:X4}", _device.Name,
                setup.RequestType, setup.Request, setup.Value, setup.Index);
            Reply(cmd.Seq, UsbIpWire.EPipe, 0, []);
            return;
        }
        if (cmd.Direction == UsbIpWire.DirIn)
        {
            var n = Math.Min(answer.Length, Math.Min(setup.Length, cmd.TransferLength));
            Reply(cmd.Seq, 0, n, answer.AsSpan(0, n));
        }
        else Reply(cmd.Seq, 0, cmd.TransferLength, []);
    }

    private void QueueInput(uint seq)
    {
        lock (_gate)
        {
            if (_pendingCount == PendingCapacity)
            {
                // The driver should never queue this many; answer the oldest with the current report.
                CompleteInput();
            }
            _pending[(_pendingHead + _pendingCount) % PendingCapacity] = seq;
            _pendingCount++;
            if (_fresh) CompleteInput();
        }
    }

    /// <summary>Completes the oldest waiting IN request with the latest report. Caller holds <see cref="_gate"/>.</summary>
    private void CompleteInput()
    {
        var seq = _pending[_pendingHead];
        _pendingHead = (_pendingHead + 1) % PendingCapacity;
        _pendingCount--;
        _fresh = false;
        var n = _latestLength;
        UsbIpWire.WriteRetSubmit(_sendInput, seq, 0, n);
        _latest.AsSpan(0, n).CopyTo(_sendInput.AsSpan(UsbIpWire.HeaderSize));
        Send(_sendInput.AsSpan(0, UsbIpWire.HeaderSize + n));
    }

    private void Unlink(in UsbIpWire.Command cmd)
    {
        var status = 0;
        lock (_gate)
        {
            foreach (var queue in (IsoQueue[])[_isoOut, _isoIn])
            {
                var victim = cmd.UnlinkSeq;
                var i = queue.Urbs.FindIndex(u => u.Seq == victim);
                if (i < 0) continue;
                Release(queue.Urbs[i]);
                queue.Urbs.RemoveAt(i);
                if (queue.Urbs.Count == 0) queue.Cursor = 0;
                status = UsbIpWire.EConnReset;
            }
            for (var i = 0; i < _pendingCount; i++)
            {
                var at = (_pendingHead + i) % PendingCapacity;
                if (_pending[at] != cmd.UnlinkSeq) continue;
                // Remove it, keeping the order of the rest.
                for (var j = i; j < _pendingCount - 1; j++)
                    _pending[(_pendingHead + j) % PendingCapacity] = _pending[(_pendingHead + j + 1) % PendingCapacity];
                _pendingCount--;
                status = UsbIpWire.EConnReset;
                break;
            }
            Span<byte> b = stackalloc byte[UsbIpWire.HeaderSize];
            UsbIpWire.WriteRetUnlink(b, cmd.Seq, status);
            Send(b);
        }
    }

    /// <summary>Completes a request on the connection thread. Rumble commands come this way, so no allocations.</summary>
    private void Reply(uint seq, int status, int actual, ReadOnlySpan<byte> data)
    {
        lock (_gate)
        {
            var size = UsbIpWire.HeaderSize + data.Length;
            if (size > _sendReply.Length) _sendReply = new byte[size]; // a long descriptor, once
            UsbIpWire.WriteRetSubmit(_sendReply, seq, status, actual);
            data.CopyTo(_sendReply.AsSpan(UsbIpWire.HeaderSize));
            Send(_sendReply.AsSpan(0, size));
        }
    }

    /// <summary>
    /// Writes to the driver; the caller holds the gate. A driver that stops reading would hold this, and with it the
    /// input path, for good: after half a second the connection is closed instead, and the session ends it.
    /// </summary>
    private void Send(ReadOnlySpan<byte> bytes)
    {
        if (_stream is not { } stream) return;
        try
        {
            stream.Write(bytes);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException)
        {
            if (ex is IOException { InnerException: SocketException { SocketErrorCode: SocketError.TimedOut } })
                Log.Warning("Virtual {Device}: the driver stopped reading; connection closed", _device.Name);
            _connection?.Dispose();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _listener.Stop();
        // Closed outside the gate: a write stuck on a driver that stopped reading may hold it.
        Volatile.Read(ref _connection)?.Dispose();
        Thread? session, clock;
        lock (_gate)
        {
            _stream?.Dispose();
            _stream = null;
            (session, clock) = (_sessionThread, _clockThread);
        }
        // Dispose may come from a Disconnected handler on the connection thread itself.
        if (_acceptThread != Thread.CurrentThread) _acceptThread.Join(1000);
        if (session is not null && session != Thread.CurrentThread) session.Join(1000);
        _isoWake.Set();
        if (clock is not null && clock != Thread.CurrentThread) clock.Join(1000);
        _isoWake.Dispose();
    }
}
