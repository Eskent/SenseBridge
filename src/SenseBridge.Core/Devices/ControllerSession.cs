using System.Diagnostics;
using SenseBridge.Diagnostics;
using SenseBridge.Hid;
using SenseBridge.Protocol;
using SenseBridge.Protocol.DualSense;
using SenseBridge.Protocol.DualShock4;
using SenseBridge.Threading;
using Serilog;

namespace SenseBridge.Devices;

/// <summary>
/// One connected controller: owns the HID handle, a reader thread and a writer thread.
/// Input is published through a lock-free <see cref="StateSnapshot{T}"/>; the UI reads it once per frame.
/// Hot loops use only preallocated buffers. See ARCHITECTURE.md "Threads per controller".
/// </summary>
public sealed class ControllerSession : IControllerView, IDisposable
{
    private static int _nextId;

    private const int ReadTimeoutMs = 50;
    private const int KeepAliveMs = 1000;
    private const int AllocationSampleEvery = 256;

    private readonly IHidDevice _device;
    private readonly IControllerProtocol _protocol;
    private readonly StateSnapshot<ControllerState> _state = new();
    private readonly StateSnapshot<OutputState> _output = new(OutputState.Default);
    private readonly AutoResetEvent _outputChanged = new(false);
    private readonly CancellationTokenSource _cts = new();
    private Thread? _reader, _writer;

    private volatile IInputSink? _sink;
    private bool _hasSequence;
    private byte _lastSequence;
    private int _disconnected;
    private long _readerAllocatedBytes;

    private ControllerSession(IHidDevice device, IControllerProtocol protocol)
    {
        _device = device;
        _protocol = protocol;
    }

    public int Id { get; } = Interlocked.Increment(ref _nextId);
    public string Path => _device.Info.Path;
    public ControllerKind Kind => _protocol.Kind;

    /// <summary>The motion sensors' calibration (a virtual DualShock 4 passes it on to games).</summary>
    public SensorCalibration Calibration => _protocol.Calibration;
    public Transport Transport => _protocol.Transport;
    public bool IsSimulated => _device is SimulatedHidDevice;
    public ControllerInfo Info { get; private set; } = null!;

    public RateCounter InputRate { get; } = new();
    public RateCounter OutputRate { get; } = new();
    public ReportRing Reports { get; } = new();

    /// <summary>Time from "report received" to "state published", measured on the reader thread.</summary>
    public LatencyHistogram ProcessingLatency { get; } = new();

    /// <summary>Bytes allocated by the reader thread since its warm-up (should stay 0).</summary>
    public long ReaderAllocatedBytes => Interlocked.Read(ref _readerAllocatedBytes);

    /// <summary>Snapshot for UIs (allocates; not for hot paths — the Host IPC sender reads the counters directly).</summary>
    public ControllerStats Stats
    {
        get
        {
            var buf = new byte[ReportRing.SlotSize];
            var n = Reports.CopyLatest(ReportDirection.In, buf);
            var lastIn = buf.AsSpan(0, n).ToArray();
            n = Reports.CopyLatest(ReportDirection.Out, buf);
            return new ControllerStats(InputRate.Snapshot(), OutputRate.Snapshot().Total, ProcessingLatency.Snapshot(),
                ReaderAllocatedBytes, lastIn, buf.AsSpan(0, n).ToArray());
        }
    }

    /// <summary>Changes whenever new input is published.</summary>
    public int StateVersion => _state.Version;

    /// <summary>
    /// Gets every parsed input report on the read thread, right after the snapshot (a virtual controller, Phase 4).
    /// It must not block or allocate. Null to stop.
    /// </summary>
    public IInputSink? InputSink
    {
        get => _sink;
        set => _sink = value;
    }

    /// <summary>Changes whenever a new output state is set.</summary>
    public int OutputVersion => _output.Version;

    /// <summary>Raised once (on an I/O thread) when the device stops responding.</summary>
    public event Action<ControllerSession, string>? Disconnected;

    public bool IsConnected => Volatile.Read(ref _disconnected) == 0;

    /// <summary>Wraps an opened device: reads feature reports and starts the I/O threads. Takes ownership of the device.</summary>
    public static ControllerSession Start(IHidDevice device, ControllerKind kind)
    {
        ArgumentNullException.ThrowIfNull(device);
        var transport = device.Info.BusType == HidBusType.Bluetooth ? Transport.Bluetooth : Transport.Usb;
        IControllerProtocol protocol = kind == ControllerKind.DualShock4
            ? new DualShock4Protocol(transport)
            : new DualSenseProtocol(kind, transport);

        var session = new ControllerSession(device, protocol);
        try
        {
            session.Info = protocol.Initialize(device);
            session.StartThreads();
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    /// <summary>Latest decoded input. Lock-free, safe from any thread.</summary>
    public ControllerState GetState() => _state.Read();

    /// <summary>
    /// Reads a feature report from the controller (id first), for a virtual DualSense that answers with the real one's
    /// calibration, pairing and firmware. Null when the controller does not answer. Never writes anything.
    /// </summary>
    public byte[]? ReadFeature(byte id)
    {
        var buffer = new byte[64];
        buffer[0] = id;
        try
        {
            var n = _device.GetFeature(buffer);
            return n > 0 ? buffer[..n] : null;
        }
        catch (Exception ex) when (ex is HidException or ObjectDisposedException)
        {
            Log.Debug("Feature report 0x{Id:X2} unavailable: {Error}", id, ex.Message);
            return null;
        }
    }

    public OutputState GetOutput() => _output.Read();

    /// <summary>
    /// Replaces the whole output state; the writer sends it as soon as possible.
    /// Call from one thread at a time (the app routes this through <see cref="ControllerCommands"/>).
    /// </summary>
    public void SetOutput(in OutputState output)
    {
        _output.Write(output);
        _outputChanged.Set();
    }

    private void StartThreads()
    {
        var name = $"{Kind}/{Transport}";
        _reader = new Thread(ReadLoop) { IsBackground = true, Name = $"SB read {name}", Priority = ThreadPriority.AboveNormal };
        _writer = new Thread(WriteLoop) { IsBackground = true, Name = $"SB write {name}", Priority = ThreadPriority.AboveNormal };
        _reader.Start();
        _writer.Start();
    }

    private void ReadLoop()
    {
        var buffer = new byte[Math.Max(_protocol.InputBufferSize, 128)];
        var local = new ControllerState();
        var token = _cts.Token;
        long reports = 0;
        long allocBaseline = -1;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var n = _device.Read(buffer, ReadTimeoutMs);
                if (n <= 0) continue;
                var received = Stopwatch.GetTimestamp();

                var report = buffer.AsSpan(0, n);
                Reports.Add(ReportDirection.In, report);
                if (!_protocol.TryParseInput(report, ref local)) continue;

                _state.Write(local);
                _sink?.OnInput(local);
                ProcessingLatency.RecordTicks(Stopwatch.GetTimestamp() - received);
                InputRate.Tick(CountLost(local.Sequence, local.SimpleMode));

                // Allocation probe: baseline after warm-up, then sample periodically.
                if (++reports % AllocationSampleEvery == 0)
                {
                    var now = GC.GetAllocatedBytesForCurrentThread();
                    if (allocBaseline < 0) allocBaseline = now;
                    else Interlocked.Exchange(ref _readerAllocatedBytes, now - allocBaseline);
                }
            }
        }
        catch (Exception ex) when (ex is HidException or ObjectDisposedException)
        {
            if (!token.IsCancellationRequested) OnDisconnected(ex.Message);
        }
    }

    private int CountLost(byte seq, bool simpleMode)
    {
        // DualSense full reports carry an 8-bit counter (PROTOCOL.md §3.2); DS4 uses 6 bits.
        if (simpleMode) return 0;
        var mask = Kind == ControllerKind.DualShock4 ? 0x3F : 0xFF;
        var lost = 0;
        if (_hasSequence)
        {
            var gap = (seq - _lastSequence - 1) & mask;
            if (gap < mask / 2) lost = gap;
        }
        _hasSequence = true;
        _lastSequence = seq;
        return lost;
    }

    private void WriteLoop()
    {
        var report = new byte[_protocol.OutputReportSize];
        var sentVersion = -1;
        var token = _cts.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var version = _output.Version;
                if (version != sentVersion)
                {
                    Send(_output.Read(), report);
                    sentVersion = version;
                }

                if (!_outputChanged.WaitOne(KeepAliveMs) && Transport == Transport.Bluetooth && !token.IsCancellationRequested)
                    sentVersion = -1; // BT keep-alive: resend current state
            }

            // Leave the controller neutral: no rumble, triggers released. Lights keep their last value.
            var neutral = _output.Read();
            neutral.RumbleLeft = neutral.RumbleRight = 0;
            neutral.LeftTrigger = TriggerEffect.Off;
            neutral.RightTrigger = TriggerEffect.Off;
            Send(neutral, report);
        }
        catch (Exception ex) when (ex is HidException or ObjectDisposedException)
        {
            if (!token.IsCancellationRequested) OnDisconnected(ex.Message);
        }
    }

    private void Send(in OutputState output, byte[] report)
    {
        _protocol.BuildOutput(output, report);
        _device.Write(report);
        Reports.Add(ReportDirection.Out, report);
        OutputRate.Tick();
    }

    private void OnDisconnected(string reason)
    {
        if (Interlocked.Exchange(ref _disconnected, 1) != 0) return;
        Log.Warning("Controller {Kind}/{Transport} disconnected: {Reason}", Kind, Transport, reason);
        _cts.Cancel();
        _outputChanged.Set();
        Disconnected?.Invoke(this, reason);
    }

    public void Dispose()
    {
        _cts.Cancel();
        _outputChanged.Set();
        if (_reader is not null && _reader != Thread.CurrentThread) _reader.Join(1000);
        if (_writer is not null && _writer != Thread.CurrentThread) _writer.Join(1000);
        _device.Dispose();
        _outputChanged.Dispose();
        _cts.Dispose();
    }
}
