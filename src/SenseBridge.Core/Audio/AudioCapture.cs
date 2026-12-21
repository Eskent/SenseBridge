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
                Data?.Invoke(silent ? default : new ReadOnlySpan<float>((void*)data, (int)frames * Channels), (int)frames, at);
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

    [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out nint data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
        [PreserveSig] int ReleaseBuffer(uint frames);
        [PreserveSig] int GetNextPacketSize(out uint frames);
    }
}
