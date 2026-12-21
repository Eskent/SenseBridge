using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace SenseBridge.Audio;

/// <summary>
/// Plays sound into one Windows sound device through WASAPI in shared mode, in the device's mix format (32-bit float).
/// A thread waits for the device's buffer event and asks <see cref="Fill"/> for each block. Used by the TestGame now,
/// and by haptics into the controller's own sound device later (SPEC §10.4).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class AudioRenderer : IDisposable
{
    private const int ShareModeShared = 0;
    private const uint StreamFlagsEventCallback = 0x00040000;
    private const uint ClsctxAll = 0x17;
    private static readonly Guid AudioClientId = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    private static readonly Guid RenderClientId = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
    private static readonly Guid ClockId = new("CD63314F-3FBA-4A1B-812C-EF96358728E7");

    private readonly IAudioClient _client;
    private readonly IAudioRenderClient _render;
    private readonly AutoResetEvent _ready = new(false);
    private readonly uint _bufferFrames;
    private IAudioClock? _clock;
    private ulong _clockFrequency;
    private long _written;
    private Thread? _thread;
    private volatile bool _stopping;

    private AudioRenderer(IAudioClient client, IAudioRenderClient render, int channels, int rate, uint bufferFrames)
    {
        _client = client;
        _render = render;
        Channels = channels;
        SampleRate = rate;
        _bufferFrames = bufferFrames;
    }

    public int Channels { get; }
    public int SampleRate { get; }

    /// <summary>Frames of sound queued in the device right now (the stream's latency, at most one buffer).</summary>
    public int QueuedFrames => _client.GetCurrentPadding(out var padding) == 0 ? (int)padding : 0;

    /// <summary>The stream's buffer, in frames: the most that can wait in it.</summary>
    public int BufferFrames => (int)_bufferFrames;

    /// <summary>
    /// Sound written but not yet played by the device, as its clock says (ms): our buffer plus whatever Windows and
    /// the driver hold. NaN when the device has no clock.
    /// </summary>
    public double PendingMs
    {
        get
        {
            if (_clock is null || _clockFrequency == 0 || _clock.GetPosition(out var position, out _) != 0) return double.NaN;
            return (Interlocked.Read(ref _written) / (double)SampleRate - position / (double)_clockFrequency) * 1000;
        }
    }

    /// <summary>
    /// The stream stopped working: the device went away or changed its format (WASAPI answers
    /// AUDCLNT_E_DEVICE_INVALIDATED), or it stopped asking for sound. Open a new one.
    /// </summary>
    public bool Failed { get; private set; }

    /// <summary>What the audio engine adds after the buffer, as Windows reports it (ms).</summary>
    public double StreamLatencyMs { get; private set; }

    /// <summary>
    /// Called on the stream's thread with room for some frames: fill <c>frames × Channels</c> interleaved floats.
    /// </summary>
    public Action<Span<float>, int>? Fill { get; set; }

    /// <summary>Opens a shared-mode stream on a device (an <see cref="AudioEndpoint.Id"/>), buffering about <paramref name="bufferMs"/>.</summary>
    public static AudioRenderer Open(string endpointId, int bufferMs = 20)
    {
        var device = AudioEndpoints.Device(endpointId) ?? throw new InvalidOperationException("The sound device is gone.");
        var iid = AudioClientId;
        Check(device.Activate(ref iid, ClsctxAll, 0, out var instance), "Activate");
        var client = (IAudioClient)instance;
        Check(client.GetMixFormat(out var format), "GetMixFormat");
        try
        {
            var channels = Marshal.ReadInt16(format, 2);
            var rate = Marshal.ReadInt32(format, 4);
            var bits = Marshal.ReadInt16(format, 14);
            if (bits != 32) throw new NotSupportedException($"The device mixes {bits}-bit sound; 32-bit float is expected.");
            Check(client.Initialize(ShareModeShared, StreamFlagsEventCallback, bufferMs * 10_000L, 0, format, 0), "Initialize");
            Check(client.GetBufferSize(out var frames), "GetBufferSize");
            var renderId = RenderClientId;
            Check(client.GetService(ref renderId, out var service), "GetService");
            var stream = new AudioRenderer(client, (IAudioRenderClient)service, channels, rate, frames);
            if (client.GetStreamLatency(out var latency) == 0) stream.StreamLatencyMs = latency / 10_000.0;
            var clockId = ClockId;
            if (client.GetService(ref clockId, out var clock) == 0 && clock is IAudioClock c && c.GetFrequency(out var frequency) == 0)
                (stream._clock, stream._clockFrequency) = (c, frequency);
            Check(client.SetEventHandle(stream._ready.SafeWaitHandle.DangerousGetHandle()), "SetEventHandle");
            return stream;
        }
        finally
        {
            Marshal.FreeCoTaskMem(format);
        }
    }

    public void Start()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "SB audio render", Priority = ThreadPriority.Highest };
        Pump(); // the first block before the clock starts
        Check(_client.Start(), "Start");
        _thread.Start();
    }

    private void Run()
    {
        var silentWaits = 0;
        while (!_stopping && !Failed)
        {
            if (!_ready.WaitOne(200))
            {
                // A running stream asks every period: two seconds of nothing means the device is gone.
                if (++silentWaits >= 10) Failed = true;
                continue;
            }
            silentWaits = 0;
            Pump();
        }
    }

    private unsafe void Pump()
    {
        var hr = _client.GetCurrentPadding(out var padding);
        if (hr < 0) Failed = true; // the device went away or changed its format
        if (hr != 0) return;
        var frames = (int)(_bufferFrames - padding);
        if (frames <= 0) return;
        hr = _render.GetBuffer((uint)frames, out var data);
        if (hr < 0) Failed = true;
        if (hr != 0) return;
        var block = new Span<float>((void*)data, frames * Channels);
        block.Clear();
        Fill?.Invoke(block, frames);
        _render.ReleaseBuffer((uint)frames, 0);
        Interlocked.Add(ref _written, frames);
    }

    private static void Check(int hr, string what)
    {
        if (hr < 0) throw new IOException($"WASAPI {what} failed (0x{hr:X8}).");
    }

    public void Dispose()
    {
        _stopping = true;
        _ready.Set();
        _thread?.Join(500);
        _client.Stop();
        _ready.Dispose();
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, uint streamFlags, long bufferDuration, long periodicity, nint format, nint sessionGuid);
        [PreserveSig] int GetBufferSize(out uint frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint frames);
        [PreserveSig] int IsFormatSupported(int shareMode, nint format, out nint closest);
        [PreserveSig] int GetMixFormat(out nint format);
        [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(nint handle);
        [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("CD63314F-3FBA-4A1B-812C-EF96358728E7"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClock
    {
        [PreserveSig] int GetFrequency(out ulong frequency);
        [PreserveSig] int GetPosition(out ulong position, out ulong qpcPosition);
        [PreserveSig] int GetCharacteristics(out uint characteristics);
    }

    [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioRenderClient
    {
        [PreserveSig] int GetBuffer(uint frames, out nint data);
        [PreserveSig] int ReleaseBuffer(uint frames, uint flags);
    }
}
