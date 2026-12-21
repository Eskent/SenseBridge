using System.Net;
using System.Net.Sockets;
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
                if (cmd.IsoLength > 0) stream.ReadExactly(new byte[cmd.IsoLength]); // not used by our devices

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
            lock (_gate) _stream = null;
            client.Dispose();
            if (!_disposed) Disconnected?.Invoke();
        }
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
    }
}
