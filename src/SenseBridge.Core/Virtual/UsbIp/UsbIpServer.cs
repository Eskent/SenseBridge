using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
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
/// Isochronous transfers (USB audio) run on a clock: a URB of N one-millisecond packets is completed N ms after the
/// previous one ended, so Windows' audio engine keeps real time. A queue that ran dry briefly is made up instead of
/// losing sound; after a longer pause the clock starts again (the approach of DSZ's <c>IsoClock</c>, MIT).
/// </para>
/// </summary>
public sealed class UsbIpServer : IDisposable
{
    private const int PendingCapacity = 32;
    private const int MaxTransfer = 1 << 20;

    private readonly VirtualUsbDevice _device;
    private readonly int _devNum;
    private readonly TcpListener _listener;
    private readonly Thread _acceptThread;
    private readonly Lock _gate = new();

    // Guarded by _gate.
    private NetworkStream? _stream;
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

    public UsbIpServer(VirtualUsbDevice device, string busId, int devNum)
    {
        _device = device;
        BusId = busId;
        _devNum = devNum;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = $"SB usbip accept {busId}" };
        _acceptThread.Start();
    }

    public string BusId { get; }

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

    /// <summary>Logs which process connected (System, PID 4, is expected for usbip-win2): measured before it is enforced.</summary>
    private void LogOwner(TcpClient client)
    {
        try
        {
            if (client.Client.LocalEndPoint is not IPEndPoint local || client.Client.RemoteEndPoint is not IPEndPoint remote) return;
            var pid = TcpOwner.ProcessOf(local, remote);
            string? name = null;
            if (pid is { } id)
            {
                try
                {
                    using var process = System.Diagnostics.Process.GetProcessById(id);
                    name = process.ProcessName;
                }
                catch (ArgumentException)
                {
                    name = "gone";
                }
            }
            Log.Information("Virtual {Device}: connection from process {Pid} ({Name})", _device.Name, pid?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "?", name ?? "?");
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Log.Debug(ex, "Virtual {Device}: connection owner unknown", _device.Name);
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
            LogOwner(client);
            try
            {
                if (!Handshake(client)) client.Dispose();
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
            {
                Log.Debug(ex, "Virtual {Device}: handshake failed", _device.Name);
                client.Dispose();
            }
        }
    }

    /// <summary>An import of our bus id starts a session; anything else is answered and closed.</summary>
    private bool Handshake(TcpClient client)
    {
        client.NoDelay = true;
        var stream = client.GetStream();
        stream.ReadTimeout = 5000;
        Span<byte> op = stackalloc byte[UsbIpWire.OpCommonSize];
        stream.ReadExactly(op);
        var code = (ushort)((op[2] << 8) | op[3]);
        if (code == UsbIpWire.OpReqDevList)
        {
            var reply = new byte[UsbIpWire.OpCommonSize + 4 + UsbIpWire.DeviceRecordSize];
            UsbIpWire.WriteOpCommon(reply, UsbIpWire.OpRepDevList, UsbIpWire.StatusOk);
            reply[11] = 1; // one device; interface records are not needed by usbip-win2
            WriteRecord(reply.AsSpan(12));
            stream.Write(reply);
            return false;
        }
        if (code != UsbIpWire.OpReqImport) return false;

        Span<byte> busId = stackalloc byte[UsbIpWire.BusIdSize];
        stream.ReadExactly(busId);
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
            _pendingHead = _pendingCount = 0;
            _fresh = _latestLength > 0;
        }
        Log.Information("Virtual {Device} attached as {BusId}", _device.Name, BusId);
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
        return true;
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
                if (cmd.TransferLength is < 0 or > MaxTransfer || cmd.Packets > 1024)
                    throw new InvalidDataException("USB/IP transfer too large");

                if (cmd.OutLength > outData.Length) outData = new byte[cmd.OutLength];
                var data = outData.AsSpan(0, cmd.OutLength);
                stream.ReadExactly(data);
                if (cmd.IsoLength > 0)
                {
                    if (cmd.IsoLength > isoDescriptors.Length) isoDescriptors = new byte[cmd.IsoLength];
                    stream.ReadExactly(isoDescriptors.AsSpan(0, cmd.IsoLength));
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
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or InvalidDataException
                                       or EndOfStreamException)
        {
            if (!_disposed) Log.Information("Virtual {Device} detached ({Reason})", _device.Name, ex.Message);
        }
        finally
        {
            lock (_gate)
            {
                _stream = null;
                ClearIso(_isoOut);
                ClearIso(_isoIn);
            }
            client.Dispose();
            if (!_disposed) Disconnected?.Invoke();
        }
    }

    // ── Isochronous ──────────────────────────────────────────────────────────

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
            lock (_gate)
            {
                var now = Stopwatch.GetTimestamp();
                next = Drain(_isoOut, now, actual, inData);
                var nextIn = Drain(_isoIn, now, actual, inData);
                if (nextIn != 0 && (next == 0 || nextIn < next)) next = nextIn;
            }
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
        Release(urb);
        Interlocked.Increment(ref _isoCompleted);
        try
        {
            _stream?.Write(_sendIso, 0, size);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // The session thread sees the broken connection and ends it.
        }
    }

    private static void Release(IsoUrb urb)
    {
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
        try
        {
            _stream?.Write(_sendInput, 0, UsbIpWire.HeaderSize + n);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // The session thread sees the broken connection and ends it.
        }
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
            _stream?.Write(b);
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
            _stream?.Write(_sendReply, 0, size);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _listener.Stop();
        lock (_gate)
        {
            _stream?.Dispose();
            _stream = null;
        }
        // Dispose may come from a Disconnected handler on the connection thread itself.
        if (_acceptThread != Thread.CurrentThread) _acceptThread.Join(1000);
        if (_sessionThread is { } session && session != Thread.CurrentThread) session.Join(1000);
        _isoWake.Set();
        if (_clockThread is { } clock && clock != Thread.CurrentThread) clock.Join(1000);
        _isoWake.Dispose();
    }
}
