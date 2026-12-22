using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace SenseBridge.Audio;

/// <summary>
/// Records what a Windows sound device plays (WASAPI loopback) or hears (a microphone, a virtual cable), in shared mode
/// and the device's 32-bit float mix format, for haptics from the PC's sound (SPEC §10.4). A thread polls every few
/// milliseconds and hands each packet to <see cref="Data"/> with the time it was captured. Nothing is changed on the
/// device.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class AudioCapture : IDisposable
{
    private const int ShareModeShared = 0;
    private const uint StreamFlagsLoopback = 0x00020000;
    private const uint ClsctxAll = 0x17;
    private const uint BufferFlagsSilent = 0x2;
    private static readonly Guid AudioClientId = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    private static readonly Guid CaptureClientId = new("C8ADBD64-E71E-48A0-A4DE-185C395CD317");

    private readonly IAudioClient _client;
    private readonly IAudioCaptureClient _capture;
    private Thread? _thread;
    private volatile bool _stopping;
    private float _peak;
    private long _packets;

    private AudioCapture(IAudioClient client, IAudioCaptureClient capture, int channels, int rate, uint channelMask)
    {
        _client = client;
        _capture = capture;
        Channels = channels;
        SampleRate = rate;
        ChannelMask = channelMask;
    }

    public int Channels { get; }
    public int SampleRate { get; }

    /// <summary>Speaker positions of the channels (WAVEFORMATEXTENSIBLE.dwChannelMask), 0 when not given.</summary>
    public uint ChannelMask { get; }

    /// <summary>
    /// A packet: interleaved float frames (null span when Windows marks it silent), frame count, and when it was
    /// captured in <see cref="Stopwatch"/> ticks. On the capture thread; must not block.
    /// </summary>
    public CaptureHandler? Data { get; set; }

    public delegate void CaptureHandler(ReadOnlySpan<float> frames, int count, long capturedAt);

    /// <summary>The device went away or changed its format: open a new capture.</summary>
    public bool Failed { get; private set; }

    /// <summary>The loudest sample and the number of packets since the last call (diagnostics).</summary>
    public (float Peak, long Packets) TakeLevel()
    {
        var peak = Interlocked.Exchange(ref _peak, 0);
        return (peak, Interlocked.Exchange(ref _packets, 0));
    }

    /// <summary>
    /// Records only what one program (and the programs it started) plays, whatever device it plays on: Windows'
    /// process loopback (Windows 11, or Windows 10 build 20348 and later). Stereo float at 48 kHz.
    /// </summary>
    public static AudioCapture OpenProcess(int processId, int bufferMs = 20)
    {
        // AUDIOCLIENT_ACTIVATION_PARAMS: type 1 = process loopback, the process, mode 0 = include its child processes.
        var parameters = Marshal.AllocHGlobal(12);
        var variant = Marshal.AllocHGlobal(24);
        var format = Marshal.AllocHGlobal(18);
        try
        {
            Marshal.WriteInt32(parameters, 0, 1);
            Marshal.WriteInt32(parameters, 4, processId);
            Marshal.WriteInt32(parameters, 8, 0);
            // PROPVARIANT VT_BLOB { cbSize, pBlobData }.
            for (var i = 0; i < 24; i += 4) Marshal.WriteInt32(variant, i, 0);
            Marshal.WriteInt16(variant, 0, 65);
            Marshal.WriteInt32(variant, 8, 12);
            Marshal.WriteIntPtr(variant, 16, parameters);

            var handler = new ActivationHandler();
            var iid = AudioClientId;
            var callback = Marshal.GetComInterfaceForObject(handler, typeof(IActivateAudioInterfaceCompletionHandler));
            try
            {
                Check(ActivateAudioInterfaceAsync(ProcessLoopbackDevice, ref iid, variant, callback, out var operation), "ActivateAudioInterfaceAsync");
                if (!handler.Done.Wait(TimeSpan.FromSeconds(3))) throw new IOException("Windows did not open the program's sound in time.");
                if (operation != 0) Marshal.Release(operation);
            }
            finally
            {
                Marshal.Release(callback);
            }
            Check(handler.Result, "process loopback");
            var client = (IAudioClient)handler.Client!;

            // WAVEFORMATEX: IEEE float, 2 channels, 48 kHz (process loopback has no mix format of its own).
            const int rate = 48_000, channels = 2;
            Marshal.WriteInt16(format, 0, 3);
            Marshal.WriteInt16(format, 2, channels);
            Marshal.WriteInt32(format, 4, rate);
            Marshal.WriteInt32(format, 8, rate * channels * 4);
            Marshal.WriteInt16(format, 12, channels * 4);
            Marshal.WriteInt16(format, 14, 32);
            Marshal.WriteInt16(format, 16, 0);
            Check(client.Initialize(ShareModeShared, StreamFlagsLoopback, bufferMs * 10_000L, 0, format, 0), "Initialize");
            var captureId = CaptureClientId;
            Check(client.GetService(ref captureId, out var service), "GetService");
            return new AudioCapture(client, (IAudioCaptureClient)service, channels, rate, 0x3);
        }
        finally
        {
            Marshal.FreeHGlobal(format);
            Marshal.FreeHGlobal(variant);
            Marshal.FreeHGlobal(parameters);
        }
    }

    /// <summary>
    /// Opens a device for recording: what an output device plays (<paramref name="loopback"/>) or what an input device
    /// hears. Buffers about <paramref name="bufferMs"/>; <see cref="Start"/> starts it.
    /// </summary>
    public static AudioCapture Open(string endpointId, bool loopback, int bufferMs = 20)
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
            // WAVE_FORMAT_EXTENSIBLE carries the speaker positions.
            var mask = (ushort)Marshal.ReadInt16(format, 0) == 0xFFFE ? (uint)Marshal.ReadInt32(format, 20) : 0;
            Check(client.Initialize(ShareModeShared, loopback ? StreamFlagsLoopback : 0, bufferMs * 10_000L, 0, format, 0), "Initialize");
            var captureId = CaptureClientId;
            Check(client.GetService(ref captureId, out var service), "GetService");
            return new AudioCapture(client, (IAudioCaptureClient)service, channels, rate, mask);
        }
        finally
        {
            Marshal.FreeCoTaskMem(format);
        }
    }

    public void Start()
    {
        Check(_client.Start(), "Start");
        _thread = new Thread(Run) { IsBackground = true, Name = "SB audio capture", Priority = ThreadPriority.Highest };
        _thread.Start();
    }

    private unsafe void Run()
    {
        while (!_stopping && !Failed)
        {
            Thread.Sleep(3);
            while (!_stopping)
            {
                if (_capture.GetNextPacketSize(out var next) < 0)
                {
                    Failed = true; // the device went away or changed its format
                    break;
                }
                if (next == 0) break;
                if (_capture.GetBuffer(out var data, out var frames, out var flags, out _, out var qpc) != 0) break;
                // The packet's capture time comes in 100 ns units of the performance counter.
                var at = qpc != 0 ? (long)(qpc / 1e7 * Stopwatch.Frequency) : Stopwatch.GetTimestamp();
                var silent = (flags & BufferFlagsSilent) != 0;
                var samples = silent ? default : new ReadOnlySpan<float>((void*)data, (int)frames * Channels);
                var peak = 0f;
                foreach (var x in samples) peak = MathF.Max(peak, MathF.Abs(x));
                if (peak > _peak) Interlocked.Exchange(ref _peak, peak);
                Interlocked.Increment(ref _packets);
                Data?.Invoke(samples, (int)frames, at);
                _capture.ReleaseBuffer(frames);
            }
        }
    }

    private static void Check(int hr, string what)
    {
        if (hr < 0) throw new IOException($"WASAPI {what} failed (0x{hr:X8}).");
    }

    public void Dispose()
    {
        _stopping = true;
        _thread?.Join(500);
        _client.Stop();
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

    private const string ProcessLoopbackDevice = @"VAD\Process_Loopback";

    [LibraryImport("Mmdevapi.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int ActivateAudioInterfaceAsync(string deviceInterfacePath, ref Guid riid, nint activationParams,
        nint completionHandler, out nint operation);

    /// <summary>Gets the activated client back from Windows' thread; agile, as ActivateAudioInterfaceAsync requires.</summary>
    private sealed class ActivationHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        public ManualResetEventSlim Done { get; } = new();
        public int Result { get; private set; } = unchecked((int)0x80004005);
        public object? Client { get; private set; }

        public int ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation)
        {
            try
            {
                var hr = operation.GetActivateResult(out var result, out var client);
                Result = hr < 0 ? hr : result;
                Client = client;
            }
            finally
            {
                Done.Set();
            }
            return 0;
        }
    }

    [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceCompletionHandler
    {
        [PreserveSig] int ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation);
    }

    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceAsyncOperation
    {
        [PreserveSig] int GetActivateResult(out int activateResult, [MarshalAs(UnmanagedType.IUnknown)] out object activatedInterface);
    }

    /// <summary>Marks the handler as callable from any thread (no methods).</summary>
    [ComImport, Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAgileObject;

    [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out nint data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
        [PreserveSig] int ReleaseBuffer(uint frames);
        [PreserveSig] int GetNextPacketSize(out uint frames);
    }
}
