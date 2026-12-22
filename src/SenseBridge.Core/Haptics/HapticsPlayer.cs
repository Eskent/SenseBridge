using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.Versioning;
using SenseBridge.Audio;
using Serilog;

namespace SenseBridge.Haptics;

/// <summary>Levels and timing of the haptics stream (for the UI and the CLI).</summary>
public readonly record struct HapticsStats(float PeakLeft, float PeakRight, double LatencyMs, long Underruns, long Dropped, bool Sounding);

/// <summary>
/// Plays through the DualSense's own sound device on a cable (SPEC §10.4, §10.8): channels 3–4 of its four drive the
/// left and right actuators (PROTOCOL.md §11), channels 1–2 the speaker or headset. Haptic sound arrives from a source
/// (<see cref="Push"/>, <see cref="PushPcm16"/>), is mixed, filtered and gained, and waits in a short ring that
/// absorbs the two devices' clock drift; speaker sound (<see cref="PushSpeaker"/>, a game's channels 1–2) has a ring
/// of its own. Classic rumble is synthesized on top (<see cref="SetRumble"/>), because while sound drives the actuators
/// the controller ignores its motor fields; <see cref="Sounding"/> tells when that is. The render thread allocates
/// nothing.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class HapticsPlayer : IDisposable
{
    private const float Audible = 1e-4f;
    private const int MaxPulses = 8;

    private readonly AudioRenderer? _renderer;
    private readonly int _channels;
    private readonly Lock _lock = new();
    private readonly StereoRing _ring, _speaker;
    private readonly int _rate;
    private readonly long _holdTicks = Stopwatch.Frequency; // sound keeps the motors off for 1 s after it stops
    private readonly long _activeTicks = Stopwatch.Frequency / 20;
    private HapticsSettings _settings = new();
    private Biquad _hpL, _hpR, _lpL, _lpR;
    private int _filterRate;
    private float _peakL, _peakR, _soundL, _soundR;
    private readonly Biquad[] _bands = new Biquad[SpectrumBands];
    private readonly float[] _bandPeaks = new float[SpectrumBands];

    /// <summary>The spectrum's bands: centre frequencies in Hz, a third of an octave apart and then some.</summary>
    public static IReadOnlyList<double> SpectrumFrequencies { get; } = [25, 40, 63, 100, 160, 250, 400, 630];

    public const int SpectrumBands = 8;
    private long _underruns;
    private double _sourceDelayMs, _latencyMs;
    private Resampler _hapticsRate, _speakerRate;
    private long _lastPush, _lastSound = long.MinValue / 2;
    private Rumble _rumble;
    private readonly PulseVoice[] _pulses = new PulseVoice[MaxPulses];
    private int _nextPulse;
    private long _testUntil;
    private WavSound? _file;
    private float[] _fileWeights = [];
    private double _filePosition, _fileStep;
    private double _testPhase, _testTime;

    private HapticsPlayer(AudioRenderer renderer) : this(renderer.SampleRate, renderer.Channels)
    {
        _renderer = renderer;
        renderer.Fill = Fill;
    }

    /// <summary>A player without a sound device: tests call <see cref="Fill"/> themselves.</summary>
    internal HapticsPlayer(int rate, int channels)
    {
        _rate = rate;
        _channels = channels;
        _ring = new StereoRing(_rate / 4); // 250 ms
        for (var b = 0; b < SpectrumBands; b++) _bands[b] = Biquad.BandPass(rate, SpectrumFrequencies[b], 1.4);
        _speaker = new StereoRing(_rate / 4);
        _rumble = new Rumble(_rate);
    }

    /// <summary>Opens the controller's sound device. It must have four channels (Windows' default for a DualSense).</summary>
    public static HapticsPlayer Open(string controllerEndpointId)
    {
        var renderer = AudioRenderer.Open(controllerEndpointId, bufferMs: 10);
        if (renderer.Channels < 4)
        {
            renderer.Dispose();
            throw new NotSupportedException(
                $"The controller's sound device has {renderer.Channels} channels; its actuators are channels 3 and 4. Set it to 4 channels (Quadraphonic) in Windows sound settings.");
        }
        var player = new HapticsPlayer(renderer);
        renderer.Start();
        Log.Information("Haptics playing on the controller's sound device ({Rate} Hz, {Channels} channels)", renderer.SampleRate, renderer.Channels);
        return player;
    }

    public int SampleRate => _rate;

    /// <summary>The sound device's buffer and the engine's own latency, in ms (diagnostics).</summary>
    public (double BufferMs, double EngineMs) DeviceLatency =>
        _renderer is null ? default : (_renderer.BufferFrames * 1000.0 / _rate, _renderer.StreamLatencyMs);

    /// <summary>
    /// How old the source's sound is when it arrives (ms; diagnostics). For what a device plays (loopback) Windows
    /// stamps the moment it is heard, so this is negative by that device's own latency.
    /// </summary>
    public double SourceDelayMs
    {
        get
        {
            lock (_lock) return _sourceDelayMs;
        }
    }

    /// <summary>Sound written but not yet played, by the device's clock (ms; diagnostics).</summary>
    public double PendingMs => _renderer?.PendingMs ?? double.NaN;

    /// <summary>The controller's sound device stopped working (unplugged, format changed): open a new player.</summary>
    public bool Failed => _renderer?.Failed ?? false;

    /// <summary>
    /// The speaker plays only the right channel (PROTOCOL.md §4.4): speaker sound is mixed to mono for it. Off for a
    /// headset, which plays stereo.
    /// </summary>
    public bool SpeakerMono { get; set; } = true;

    /// <summary>A game's channels 1–2 (its sound for the controller's speaker) play on the real one.</summary>
    public bool GameSpeaker { get; set; } = true;

    /// <summary>A game's channels 3–4 drive the actuators (the profile's source is the game).</summary>
    public bool GameHaptics { get; set; } = true;

    /// <summary>The strongest the actuators are ever driven (0.1–1 of full scale); louder sound bends softly under it.</summary>
    public float Ceiling { get; set; } = 1;

    public HapticsSettings Settings
    {
        get => _settings;
        set
        {
            lock (_lock)
            {
                _settings = value ?? new HapticsSettings();
                _filterRate = 0; // redesigned with the next block
            }
        }
    }

    /// <summary>
    /// The source (or a test, or a pulse) sounded within the last second. Meanwhile the controller's output reports
    /// must leave the motor fields unmarked, or the actuators ignore the sound (PROTOCOL.md §11).
    /// </summary>
    public bool Sounding => Stopwatch.GetTimestamp() - Interlocked.Read(ref _lastSound) < _holdTicks;

    /// <summary>Raised on the source's thread when <see cref="Sounding"/> turns on. Must not block.</summary>
    public event Action? SoundStarted;

    /// <summary>
    /// Plays a sound file on the actuators, on top of whatever else plays, with the profile's strength and balance.
    /// A four-channel file is taken as made for a DualSense (channels 3–4 are the actuators); others are folded as
    /// speakers are. Replaces a file still playing.
    /// </summary>
    public void PlayFile(WavSound sound)
    {
        var weights = sound.Channels == 4 ? [0f, 0f, 0f, 0f, 1f, 0f, 0f, 1f] : HapticsMix.Weights(sound.Channels, 0);
        lock (_lock)
        {
            _file = sound;
            _fileWeights = weights;
            _filePosition = 0;
            _fileStep = sound.SampleRate / (double)_rate;
        }
        MarkSound(Stopwatch.GetTimestamp());
    }

    /// <summary>A file is playing (<see cref="PlayFile"/>).</summary>
    public bool PlayingFile
    {
        get
        {
            lock (_lock) return _file is not null;
        }
    }

    /// <summary>Plays a test sweep (40→250 Hz, both sides) for a while, on top of whatever else plays.</summary>
    public void PlayTest(double seconds)
    {
        var now = Stopwatch.GetTimestamp();
        Interlocked.Exchange(ref _testUntil, now + (long)(seconds * Stopwatch.Frequency));
        MarkSound(now);
    }

    /// <summary>A short decaying tone: a click for a button, a bump for a trigger. Amplitudes 0–1 per side.</summary>
    public void Pulse(float left, float right, float hz, float ms)
    {
        lock (_lock)
        {
            _pulses[_nextPulse] = new PulseVoice(left, right, hz, (int)(ms * _rate / 1000));
            _nextPulse = (_nextPulse + 1) % MaxPulses; // the oldest gives way
        }
        MarkSound(Stopwatch.GetTimestamp());
    }

    /// <summary>Classic rumble (0–255 each): the heavy motor as a low tone on the left, the light one higher on the right.</summary>
    public void SetRumble(byte heavy, byte light)
    {
        lock (_lock) _rumble.SetTarget(heavy / 255f, light / 255f);
    }

    /// <summary>
    /// Sound to play as haptics: interleaved float frames (empty for silence), at any rate. <paramref name="weights"/>
    /// holds a left and a right weight per channel (<see cref="HapticsMix.Weights"/>). <paramref name="capturedAt"/>
    /// (Stopwatch ticks) is when the source had it, for the latency. On the source's thread.
    /// </summary>
    public void Push(ReadOnlySpan<float> frames, int channels, int count, int sourceRate, ReadOnlySpan<float> weights, long capturedAt)
    {
        var now = Stopwatch.GetTimestamp();
        var sounded = false;
        lock (_lock)
        {
            var s = _settings;
            if (_filterRate != sourceRate)
            {
                _hpL = _hpR = Biquad.HighPass(sourceRate, Math.Clamp(s.HighPass, 10, 200));
                _lpL = _lpR = Biquad.LowPass(sourceRate, Math.Clamp(s.LowPass, 60, 1000));
                _filterRate = sourceRate;
            }
            var (gainL, gainR) = Gains(s);
            var step = sourceRate / (double)_rate;
            for (var i = 0; i < count; i++)
            {
                float l = 0, r = 0;
                if (!frames.IsEmpty)
                {
                    var o = i * channels;
                    for (var c = 0; c < channels; c++)
                    {
                        var x = frames[o + c];
                        l += x * weights[c * 2];
                        r += x * weights[c * 2 + 1];
                    }
                }
                l = _lpL.Process(_hpL.Process(l));
                r = _lpR.Process(_hpR.Process(r));
                if (!s.Stereo) l = r = (l + r) * 0.5f;
                l *= gainL;
                r *= gainR;
                if (MathF.Abs(l) > Audible || MathF.Abs(r) > Audible) sounded = true;
                if (sourceRate == _rate) _ring.Write(l, r);
                else _hapticsRate.Feed(l, r, step, _ring);
            }
            var delay = (now - capturedAt) * 1000.0 / Stopwatch.Frequency;
            _sourceDelayMs = _lastPush == 0 ? delay : _sourceDelayMs * 0.9 + delay * 0.1;
            _lastPush = now;
        }
        if (sounded) MarkSound(now);
    }

    /// <summary>
    /// Speaker or headset sound (channels 1–2): interleaved float frames of any layout and rate, folded to stereo by
    /// <paramref name="weights"/>, and to mono while <see cref="SpeakerMono"/>. On the source's thread.
    /// </summary>
    public void PushSpeaker(ReadOnlySpan<float> frames, int channels, int count, int sourceRate, ReadOnlySpan<float> weights)
    {
        lock (_lock)
        {
            var mono = SpeakerMono;
            var step = sourceRate / (double)_rate;
            for (var i = 0; i < count; i++)
            {
                float l = 0, r = 0;
                if (!frames.IsEmpty)
                {
                    var o = i * channels;
                    for (var c = 0; c < channels; c++)
                    {
                        var x = frames[o + c];
                        l += x * weights[c * 2];
                        r += x * weights[c * 2 + 1];
                    }
                }
                if (mono) l = r = (l + r) * 0.5f;
                if (sourceRate == _rate) _speaker.Write(l, r);
                else _speakerRate.Feed(l, r, step, _speaker);
            }
        }
    }

    /// <summary>
    /// Plays what a sound device plays (<paramref name="loopback"/>) or hears, until the returned capture is disposed:
    /// as haptics, on the speaker, or both. <paramref name="skipActuators"/> leaves out channels 3–4, for the
    /// controller's own device: they are ours.
    /// </summary>
    public AudioCapture Listen(string endpointId, bool loopback, bool skipActuators, bool haptics = true, bool speaker = false)
    {
        var capture = AudioCapture.Open(endpointId, loopback);
        var weights = HapticsMix.Weights(capture.Channels, capture.ChannelMask, skipActuators ? 0b1100u : 0);
        var stereo = HapticsMix.Weights(capture.Channels, capture.ChannelMask);
        var (channels, rate) = (capture.Channels, capture.SampleRate);
        capture.Data = (frames, count, at) =>
        {
            if (haptics) Push(frames, channels, count, rate, weights, at);
            if (speaker) PushSpeaker(frames, channels, count, rate, stereo);
        };
        capture.Start();
        return capture;
    }

    /// <summary>Plays what one program (and the programs it started) plays, as haptics (Windows' process loopback).</summary>
    public AudioCapture ListenToProgram(int processId)
    {
        var capture = AudioCapture.OpenProcess(processId);
        var weights = HapticsMix.Weights(capture.Channels, capture.ChannelMask);
        var (channels, rate) = (capture.Channels, capture.SampleRate);
        capture.Data = (frames, count, at) => Push(frames, channels, count, rate, weights, at);
        capture.Start();
        return capture;
    }

    /// <summary>
    /// Plays what a game writes to the virtual DualSense: channels 3 and 4 on the actuators, and 1 and 2 on the speaker
    /// while <see cref="GameSpeaker"/>. Clear the device's <see cref="Virtual.UsbIp.DualSenseDevice.RenderTap"/> to stop.
    /// </summary>
    public void Follow(Virtual.UsbIp.DualSenseDevice game) =>
        game.RenderTap = pcm => PushPcm16(pcm, Virtual.UsbIp.DualSenseDevice.RenderChannels, 2, 3);

    /// <summary>
    /// A game's 16-bit PCM at the controller's rate (the virtual DualSense's stream): its actuator channels play as
    /// they are, with the gain and balance only, because the game made them for the actuators. With four channels the
    /// first two are the game's speaker sound.
    /// </summary>
    public void PushPcm16(ReadOnlySpan<byte> pcm, int channels, int leftChannel, int rightChannel)
    {
        var now = Stopwatch.GetTimestamp();
        var frameBytes = channels * 2;
        var sounded = false;
        lock (_lock)
        {
            var (gainL, gainR) = Gains(_settings);
            var speaker = GameSpeaker && channels >= 4;
            var haptics = GameHaptics;
            var mono = SpeakerMono;
            for (var at = 0; at + frameBytes <= pcm.Length; at += frameBytes)
            {
                if (haptics)
                {
                    var l = BinaryPrimitives.ReadInt16LittleEndian(pcm[(at + leftChannel * 2)..]) / 32768f * gainL;
                    var r = BinaryPrimitives.ReadInt16LittleEndian(pcm[(at + rightChannel * 2)..]) / 32768f * gainR;
                    if (MathF.Abs(l) > Audible || MathF.Abs(r) > Audible) sounded = true;
                    _ring.Write(l, r);
                }
                if (!speaker) continue;
                var sl = BinaryPrimitives.ReadInt16LittleEndian(pcm[at..]) / 32768f;
                var sr = BinaryPrimitives.ReadInt16LittleEndian(pcm[(at + 2)..]) / 32768f;
                if (mono) sl = sr = (sl + sr) * 0.5f;
                _speaker.Write(sl, sr);
            }
            if (haptics)
            {
                _sourceDelayMs = 0;
                _lastPush = now;
            }
        }
        if (sounded) MarkSound(now);
    }

    private static (float Left, float Right) Gains(HapticsSettings s)
    {
        var gain = (float)Math.Clamp(s.Gain, 0, 2);
        var balance = (float)Math.Clamp(s.Balance, -1, 1);
        return (gain * Math.Min(1, 1 - balance), gain * Math.Min(1, 1 + balance));
    }

    private void MarkSound(long now)
    {
        var before = Interlocked.Exchange(ref _lastSound, now);
        if (now - before >= _holdTicks) SoundStarted?.Invoke();
    }

    /// <summary>
    /// The render thread: the haptic ring into channels 3–4 of <paramref name="block"/> (cleared by the caller), plus
    /// rumble, pulses and the test sweep; the speaker ring into channels 1–2.
    /// </summary>
    internal void Fill(Span<float> block, int frames)
    {
        var ch = _channels;
        var now = Stopwatch.GetTimestamp();
        var testing = now < Interlocked.Read(ref _testUntil);
        WavSound? file;
        float peakL = 0, peakR = 0;
        var ceiling = Math.Clamp(Ceiling, 0.1f, 1f);
        lock (_lock)
        {
            var s = _settings;
            // A source that runs ahead (a faster clock, a burst after a stall) would add latency: back to the target.
            var target = _rate * Math.Clamp(s.BufferMs, 5, 60) / 1000;
            var limit = Math.Max(target * 3, target + frames);
            _ring.Trim(target, limit);
            _speaker.Trim(target, limit);
            var active = now - _lastPush < _activeTicks;
            file = _file;
            var (fileL, fileR) = Gains(s);
            var rumbleGain = (float)Math.Clamp(s.Rumble, 0, 2);
            for (var i = 0; i < frames; i++)
            {
                if (!_ring.Read(out var l, out var r) && active) _underruns++;
                _soundL = MathF.Max(_soundL, MathF.Abs(l));
                _soundR = MathF.Max(_soundR, MathF.Abs(r));
                var (rl, rr) = _rumble.Next();
                l += rl * rumbleGain;
                r += rr * rumbleGain;
                for (var p = 0; p < MaxPulses; p++)
                {
                    ref var pulse = ref _pulses[p];
                    if (pulse.Left <= 0 && pulse.Right <= 0) continue;
                    var v = pulse.Next(_rate);
                    l += v * pulse.Left;
                    r += v * pulse.Right;
                    if (pulse.Done) pulse = default;
                }
                if (file is not null)
                {
                    // The file at its own rate, the nearest frame (haptics need no finer resampling).
                    var frame = (int)_filePosition;
                    if (frame * file.Channels >= file.Samples.Length)
                    {
                        file = _file = null;
                    }
                    else
                    {
                        float fl = 0, fr = 0;
                        for (var c = 0; c < file.Channels; c++)
                        {
                            var x = file.Samples[frame * file.Channels + c];
                            fl += x * _fileWeights[c * 2];
                            fr += x * _fileWeights[c * 2 + 1];
                        }
                        l += fl * fileL;
                        r += fr * fileR;
                        _filePosition += _fileStep;
                    }
                }
                if (testing)
                {
                    var hz = 40 + 210 * (_testTime % 2) / 2;
                    _testPhase += 2 * Math.PI * hz / _rate;
                    _testTime += 1.0 / _rate;
                    var v = (float)(0.7 * Math.Sin(_testPhase));
                    l += v;
                    r += v;
                }
                l = ceiling * SoftClip.Apply(l / ceiling);
                r = ceiling * SoftClip.Apply(r / ceiling);
                // What the actuators get, band by band, for the page's live spectrum.
                var mono = (l + r) * 0.5f;
                for (var b = 0; b < SpectrumBands; b++)
                    _bandPeaks[b] = MathF.Max(_bandPeaks[b], MathF.Abs(_bands[b].Process(mono)));
                peakL = MathF.Max(peakL, MathF.Abs(l));
                peakR = MathF.Max(peakR, MathF.Abs(r));
                var o = i * ch;
                block[o + 2] = l;
                block[o + 3] = r;
                if (_speaker.Read(out var sl, out var sr))
                {
                    block[o] = Math.Clamp(sl, -1f, 1f);
                    block[o + 1] = Math.Clamp(sr, -1f, 1f);
                }
            }
            _peakL = MathF.Max(_peakL, peakL);
            _peakR = MathF.Max(_peakR, peakR);
            if (active)
            {
                // What the device still holds, by its clock when it has one.
                var device = _renderer is null ? 0 : _renderer.PendingMs is var pending and not double.NaN ? pending
                    : _renderer.QueuedFrames * 1000.0 / _rate + _renderer.StreamLatencyMs;
                var latency = _sourceDelayMs + _ring.Count * 1000.0 / _rate + device;
                _latencyMs = _latencyMs == 0 ? latency : _latencyMs * 0.95 + latency * 0.05;
            }
        }
        if (testing || file is not null) Interlocked.Exchange(ref _lastSound, now);
    }

    /// <summary>The source's own sound (no rumble, pulses or test) since the last call, 0–1 per side: for the triggers.</summary>
    public (float Left, float Right) TakeSoundLevels()
    {
        lock (_lock)
        {
            var levels = (_soundL, _soundR);
            _soundL = _soundR = 0;
            return levels;
        }
    }

    /// <summary>Peaks since the last call, the latency (source → controller's sound device), counters.</summary>
    /// <summary>The loudest the actuators got in each band since the last call, 0–1 (<see cref="SpectrumFrequencies"/>).</summary>
    public void TakeSpectrum(Span<float> bands)
    {
        lock (_lock)
        {
            for (var b = 0; b < SpectrumBands && b < bands.Length; b++)
            {
                bands[b] = Math.Min(1, _bandPeaks[b]);
                _bandPeaks[b] = 0;
            }
        }
    }

    public HapticsStats TakeStats()
    {
        lock (_lock)
        {
            var s = new HapticsStats(_peakL, _peakR, _latencyMs, _underruns, _ring.Dropped, Sounding);
            _peakL = _peakR = 0;
            return s;
        }
    }

    public void Dispose()
    {
        if (_renderer is null) return;
        _renderer.Dispose();
        Log.Information("Haptics stopped");
    }

    /// <summary>
    /// Classic rumble on the actuators, as the controller's own rumble emulation feels: the heavy motor a low tone on
    /// the left, the light motor a quieter, higher one on the right (the approach DSZ takes). Pitch rises a little with
    /// the level; the level eases in over 10 ms and out over 60 ms, so motor steps do not click. Weak rumble is lifted
    /// (the mean of the level and its square root) so it can still be felt.
    /// </summary>
    private struct Rumble(int rate)
    {
        private readonly float _attack = 1 - MathF.Exp(-1f / (rate * 0.010f));
        private readonly float _release = 1 - MathF.Exp(-1f / (rate * 0.060f));
        private readonly float _rate = rate;
        private float _heavy, _light, _heavyTarget, _lightTarget;
        private float _heavyPhase, _lightPhase;

        public void SetTarget(float heavy, float light)
        {
            _heavyTarget = Lift(heavy) * 0.8f;
            _lightTarget = Lift(light) * 0.4f;
        }

        private static float Lift(float level) => level <= 0 ? 0 : (level + MathF.Sqrt(level)) / 2;

        public (float Left, float Right) Next()
        {
            if (_heavy < 1e-5f && _light < 1e-5f && _heavyTarget == 0 && _lightTarget == 0) return (0, 0);
            _heavy += (_heavyTarget - _heavy) * (_heavyTarget > _heavy ? _attack : _release);
            _light += (_lightTarget - _light) * (_lightTarget > _light ? _attack : _release);
            _heavyPhase += (36 + 16 * _heavy) / _rate;
            _lightPhase += (90 + 30 * _light) / _rate;
            if (_heavyPhase >= 1) _heavyPhase -= 1;
            if (_lightPhase >= 1) _lightPhase -= 1;
            return (_heavy * MathF.Sin(_heavyPhase * MathF.Tau), _light * MathF.Sin(_lightPhase * MathF.Tau));
        }
    }

    /// <summary>A tone that decays to nothing over its length.</summary>
    private struct PulseVoice(float left, float right, float hz, int frames)
    {
        public readonly float Left = left, Right = right;
        private readonly int _frames = Math.Max(1, frames);
        private readonly float _hz = hz;
        private int _at;

        public readonly bool Done => _at >= _frames;

        public float Next(int rate)
        {
            var t = (float)_at / _frames;
            var v = MathF.Sin(MathF.Tau * _hz * _at / rate) * (1 - t) * (1 - t);
            _at++;
            return v;
        }
    }
}

/// <summary>How a source's channels fold into the two actuators.</summary>
public static class HapticsMix
{
    // Speaker positions of WAVEFORMATEXTENSIBLE.dwChannelMask (ksmedia.h).
    private const uint FrontLeft = 0x1, FrontRight = 0x2, FrontCenter = 0x4, LowFrequency = 0x8, BackLeft = 0x10, BackRight = 0x20,
        FrontLeftOfCenter = 0x40, FrontRightOfCenter = 0x80, SideLeft = 0x200, SideRight = 0x400;

    /// <summary>
    /// A left and a right weight per channel. Channels follow the set bits of <paramref name="mask"/> from the lowest
    /// (0 = the usual order: left, right, then shared). Left speakers drive the left actuator, right ones the right,
    /// centre and bass both. <paramref name="skip"/> leaves channels out (bit n = channel n).
    /// </summary>
    public static float[] Weights(int channels, uint mask, uint skip = 0)
    {
        var w = new float[channels * 2];
        if (channels == 1)
        {
            (w[0], w[1]) = (1, 1);
            return w;
        }
        if (mask == 0) mask = channels == 2 ? FrontLeft | FrontRight : uint.MaxValue;
        var bit = 0;
        for (var c = 0; c < channels; c++)
        {
            while (bit < 32 && (mask & (1u << bit)) == 0) bit++;
            var position = bit < 32 ? 1u << bit : 0;
            bit++;
            if ((skip & (1u << c)) != 0) continue;
            (w[c * 2], w[c * 2 + 1]) = position switch
            {
                FrontLeft => (1f, 0f),
                FrontRight => (0f, 1f),
                FrontCenter => (0.7f, 0.7f),
                LowFrequency => (1f, 1f),
                BackLeft or SideLeft => (0.7f, 0f),
                BackRight or SideRight => (0f, 0.7f),
                FrontLeftOfCenter => (0.85f, 0f),
                FrontRightOfCenter => (0f, 0.85f),
                _ => (0.5f, 0.5f),
            };
        }
        return w;
    }
}
