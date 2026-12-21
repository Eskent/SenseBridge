using System.Diagnostics;
using System.Runtime.Versioning;
using SenseBridge.Audio;

namespace SenseBridge.Haptics;

/// <summary>
/// Measures how long vibration takes to reach the actuators, end to end: plays short pulses and listens for them with
/// the controller's own microphone, which hears the actuators move. The capture stamps each packet with the time the
/// microphone took it, so the latency should count the way out (our buffer, Windows, USB, the actuator) and not the way
/// back. To check what the microphone's own path adds, <see cref="Listen"/> times sounds of known moments instead,
/// such as a button's click against its input report. Diagnostics only: the pulses are strong enough to feel.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class HapticsProbe : IDisposable
{
    private const double PulseMs = 40;
    private const double WaitMs = 400;
    private readonly Action? _pulse;
    private readonly AudioCapture _mic;
    private readonly Lock _lock = new();
    private readonly List<double> _results = [];
    private readonly Thread? _thread;
    private readonly int _count;
    private volatile bool _stopping;
    private long _issuedAt;   // Stopwatch ticks of the pending pulse, 0 when none
    private double _noise;    // mean |x| of the quiet before it
    private long _noiseSamples;
    private double _noiseSum;
    private float _loudest, _recent;

    private HapticsProbe(Action? pulse, AudioCapture mic, int count)
    {
        _pulse = pulse;
        _mic = mic;
        _count = count;
        if (pulse is not null) _thread = new Thread(Run) { IsBackground = true, Name = "SB haptics probe" };
    }

    /// <summary>Pulses through haptics: 40 ms at 160 Hz on both actuators.</summary>
    public static Action HapticsPulse(HapticsPlayer player) => () => player.Pulse(1, 1, 160, (float)PulseMs);

    /// <summary>
    /// Starts <paramref name="count"/> pulses (<paramref name="pulse"/> plays one; it may take up to 100 ms), heard by
    /// the controller's microphone.
    /// </summary>
    public static HapticsProbe Start(Action pulse, string micEndpointId, int count = 20)
    {
        var mic = AudioCapture.Open(micEndpointId, loopback: false, bufferMs: 10);
        var probe = new HapticsProbe(pulse, mic, count);
        mic.Data = probe.OnMic;
        mic.Start();
        probe._thread!.Start();
        return probe;
    }

    /// <summary>Listens only: each <see cref="Expect"/> marks a moment whose sound the microphone should hear.</summary>
    public static HapticsProbe Listen(string micEndpointId)
    {
        var mic = AudioCapture.Open(micEndpointId, loopback: false, bufferMs: 10);
        var probe = new HapticsProbe(null, mic, 0);
        mic.Data = probe.OnMic;
        mic.Start();
        return probe;
    }

    /// <summary>
    /// Times the clicks of <paramref name="presses"/> button presses against their input reports (within a ms of
    /// arrival), then is <see cref="Done"/>.
    /// </summary>
    public static HapticsProbe ListenToButtons(Devices.ControllerSession controller, string micEndpointId, int presses)
    {
        var probe = Listen(micEndpointId);
        var thread = new Thread(() =>
        {
            var before = controller.GetState().Buttons;
            for (var n = 0; n < presses && !probe._stopping;)
            {
                Thread.Sleep(1);
                var now = controller.GetState().Buttons;
                if ((now & ~before) != 0)
                {
                    probe.Expect(Stopwatch.GetTimestamp());
                    n++;
                }
                before = now;
            }
            Thread.Sleep((int)WaitMs);
            probe.Done = true;
        })
        { IsBackground = true, Name = "SB haptics probe" };
        thread.Start();
        return probe;
    }

    /// <summary>A sound starts now (Stopwatch ticks): the next loud enough sample is its arrival.</summary>
    public void Expect(long at)
    {
        lock (_lock)
        {
            if (_issuedAt != 0) Missed++;
            _noise = _noiseSamples > 0 ? _noiseSum / _noiseSamples : 0;
            _noiseSum = 0;
            _noiseSamples = 0;
            _issuedAt = at;
        }
    }

    /// <summary>Latencies measured so far, in ms (pulse asked for → the microphone heard it).</summary>
    public IReadOnlyList<double> Results
    {
        get
        {
            lock (_lock) return [.. _results];
        }
    }

    /// <summary>Pulses that the microphone did not hear within <see cref="WaitMs"/>.</summary>
    public int Missed { get; private set; }

    /// <summary>All pulses were played and listened for.</summary>
    public bool Done { get; private set; }

    /// <summary>The loudest sample the microphone took (0–1): near 0 means it is muted or hears nothing.</summary>
    public float Loudest => _loudest;

    /// <summary>The loudest sample since the last call.</summary>
    public float TakeLoudest()
    {
        lock (_lock)
        {
            var loudest = _recent;
            _recent = 0;
            return loudest;
        }
    }

    private void Run()
    {
        Thread.Sleep(300); // the microphone's first packets, and the quiet to measure
        for (var i = 0; i < _count && !_stopping; i++)
        {
            lock (_lock)
            {
                _noise = _noiseSamples > 0 ? _noiseSum / _noiseSamples : 0;
                _issuedAt = Stopwatch.GetTimestamp();
            }
            _pulse!();
            Thread.Sleep((int)WaitMs);
            lock (_lock)
            {
                if (_issuedAt != 0) Missed++;
                _issuedAt = 0;
                _noiseSum = 0;
                _noiseSamples = 0;
            }
            Thread.Sleep(150 + Random.Shared.Next(100)); // not in step with any buffer
        }
        Done = true;
    }

    private void OnMic(ReadOnlySpan<float> frames, int count, long capturedAt)
    {
        if (frames.IsEmpty) return;
        var channels = _mic.Channels;
        lock (_lock)
        {
            for (var i = 0; i < count; i++)
            {
                var x = MathF.Abs(frames[i * channels]);
                if (x > _loudest) _loudest = x;
                if (x > _recent) _recent = x;
                if (_issuedAt == 0)
                {
                    _noiseSum += x;
                    _noiseSamples++;
                    continue;
                }
                var heardAt = capturedAt + (long)((double)i / _mic.SampleRate * Stopwatch.Frequency);
                if (heardAt < _issuedAt) continue;
                // Well above the room's noise: the actuators started.
                if (x > Math.Max(0.02, _noise * 10))
                {
                    _results.Add((heardAt - _issuedAt) * 1000.0 / Stopwatch.Frequency);
                    _issuedAt = 0;
                }
            }
        }
    }

    public void Dispose()
    {
        _stopping = true;
        _thread?.Join(2000);
        _mic.Dispose();
    }
}
