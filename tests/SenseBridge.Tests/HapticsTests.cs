using SenseBridge.Audio;
using SenseBridge.Haptics;
using SenseBridge.Profiles;
using SenseBridge.Protocol;
using SenseBridge.Protocol.DualSense;

namespace SenseBridge.Tests;

/// <summary>Haptics from sound (SPEC §10.4): filters, the mix into two actuators, the player's ring, report flags.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")] // the player is; these tests use it without a sound device
public class HapticsTests
{
    private const int Rate = 48_000;

    [Theory]
    [InlineData(400, 20, 1.0, 0.03)]
    [InlineData(400, 400, 0.707, 0.03)]
    [InlineData(400, 4000, 0.0, 0.01)]
    public void LowPassFollowsItsCutoff(double cutoff, double hz, double expected, double tolerance)
    {
        var f = Biquad.LowPass(Rate, cutoff);
        Assert.InRange(f.Response(Rate, hz), expected - tolerance, expected + tolerance);
    }

    [Theory]
    [InlineData(20, 5, 0.06)]
    [InlineData(20, 20, 0.707)]
    [InlineData(20, 200, 1.0)]
    public void HighPassFollowsItsCutoff(double cutoff, double hz, double expected)
    {
        var f = Biquad.HighPass(Rate, cutoff);
        Assert.InRange(f.Response(Rate, hz), expected - 0.03, expected + 0.03);
    }

    [Fact]
    public void FilteringASineGivesTheResponseItPromises()
    {
        var f = Biquad.LowPass(Rate, 200);
        var expected = f.Response(Rate, 400);
        float peak = 0;
        for (var i = 0; i < Rate; i++)
        {
            var y = f.Process(MathF.Sin(MathF.Tau * 400 * i / Rate));
            if (i > Rate / 2) peak = MathF.Max(peak, MathF.Abs(y));
        }
        Assert.InRange(peak, expected * 0.97, expected * 1.03);
    }

    [Fact]
    public void SoftClipIsUntouchedBelowTheKneeAndNeverReachesFullScale()
    {
        Assert.Equal(0.5f, SoftClip.Apply(0.5f));
        Assert.Equal(-0.8f, SoftClip.Apply(-0.8f));
        var last = 0f;
        for (var x = 0.8f; x < 20; x += 0.05f)
        {
            var y = SoftClip.Apply(x);
            Assert.True(y >= last && y < 1, $"{x} → {y}");
            Assert.Equal(-y, SoftClip.Apply(-x));
            last = y;
        }
    }

    [Fact]
    public void StereoGoesLeftAndRight()
    {
        var w = HapticsMix.Weights(2, 0);
        Assert.Equal([1f, 0f, 0f, 1f], w);
    }

    [Fact]
    public void SurroundFoldsIntoTwoSides()
    {
        // 5.1: front left, front right, centre, bass, back left, back right.
        var w = HapticsMix.Weights(6, 0x3F);
        Assert.Equal((1f, 0f), (w[0], w[1]));
        Assert.Equal((0f, 1f), (w[2], w[3]));
        Assert.Equal((0.7f, 0.7f), (w[4], w[5]));
        Assert.Equal((1f, 1f), (w[6], w[7]));
        Assert.Equal((0.7f, 0f), (w[8], w[9]));
        Assert.Equal((0f, 0.7f), (w[10], w[11]));
    }

    [Fact]
    public void TheControllersOwnActuatorChannelsCanBeLeftOut()
    {
        // Its four channels as quadraphonic: front pair (speaker), back pair (actuators).
        var w = HapticsMix.Weights(4, 0x33, skip: 0b1100);
        Assert.Equal([1f, 0f, 0f, 1f, 0f, 0f, 0f, 0f], w);
    }

    [Fact]
    public void MonoDrivesBoth() => Assert.Equal([1f, 1f], HapticsMix.Weights(1, 0));

    private static float[] Sine(double hz, float amplitude, int frames, int channels = 2, int rate = Rate, int channel = -1)
    {
        var a = new float[frames * channels];
        for (var i = 0; i < frames; i++)
        {
            var v = amplitude * MathF.Sin((float)(2 * Math.PI * hz * i / rate));
            for (var c = 0; c < channels; c++)
                if (channel < 0 || channel == c) a[i * channels + c] = v;
        }
        return a;
    }

    /// <summary>Pushes in 10 ms packets and renders in step, as the two threads do; returns the last block.</summary>
    private static float[] Play(HapticsPlayer p, float[] source, int sourceRate = Rate, int channels = 2, float[]? weights = null)
    {
        weights ??= HapticsMix.Weights(channels, 0);
        var packet = sourceRate / 100;
        var block = new float[Rate / 100 * 4];
        for (var at = 0; at + packet <= source.Length / channels; at += packet)
        {
            p.Push(source.AsSpan(at * channels, packet * channels), channels, packet, sourceRate, weights,
                System.Diagnostics.Stopwatch.GetTimestamp());
            Array.Clear(block);
            p.Fill(block, Rate / 100);
        }
        return block;
    }

    private static (float Left, float Right, float Speaker) Peaks(float[] block)
    {
        float l = 0, r = 0, s = 0;
        for (var i = 0; i < block.Length; i += 4)
        {
            s = MathF.Max(s, MathF.Max(MathF.Abs(block[i]), MathF.Abs(block[i + 1])));
            l = MathF.Max(l, MathF.Abs(block[i + 2]));
            r = MathF.Max(r, MathF.Abs(block[i + 3]));
        }
        return (l, r, s);
    }

    [Fact]
    public void MusicInTheBandReachesTheActuatorsAndNotTheSpeaker()
    {
        var p = new HapticsPlayer(Rate, 4);
        var (l, r, s) = Peaks(Play(p, Sine(100, 0.5f, Rate / 2)));
        Assert.InRange(l, 0.45f, 0.55f);
        Assert.InRange(r, 0.45f, 0.55f);
        Assert.Equal(0, s);
        Assert.True(p.Sounding);
    }

    [Fact]
    public void SoundAboveTheHighCutIsDropped()
    {
        var p = new HapticsPlayer(Rate, 4);
        var (l, _, _) = Peaks(Play(p, Sine(3000, 0.5f, Rate / 2)));
        Assert.True(l < 0.02f, $"{l}");
    }

    [Fact]
    public void GainMonoAndBalanceShapeTheSides()
    {
        var p = new HapticsPlayer(Rate, 4) { Settings = new HapticsSettings { Gain = 0.5, Stereo = false } };
        var (l, r, _) = Peaks(Play(p, Sine(100, 0.8f, Rate / 2, channel: 0)));
        // Left only, mixed to both sides at half, at half gain.
        Assert.InRange(l, 0.18f, 0.22f);
        Assert.InRange(r, 0.18f, 0.22f);

        p.Settings = new HapticsSettings { Balance = -1 };
        (l, r, _) = Peaks(Play(p, Sine(100, 0.5f, Rate / 2)));
        Assert.InRange(l, 0.45f, 0.55f);
        Assert.Equal(0, r);
    }

    [Fact]
    public void ADifferentRateIsResampled()
    {
        var p = new HapticsPlayer(Rate, 4);
        var source = Sine(100, 0.5f, 44_100, rate: 44_100);
        var (l, _, _) = Peaks(Play(p, source, sourceRate: 44_100));
        Assert.InRange(l, 0.45f, 0.55f);
        Assert.Equal(0, p.TakeStats().Underruns);
    }

    [Fact]
    public void ASourceThatRunsAheadIsTrimmedBackToTheBuffer()
    {
        var p = new HapticsPlayer(Rate, 4);
        var weights = HapticsMix.Weights(2, 0);
        var burst = Sine(100, 0.5f, Rate / 5); // 200 ms at once, after a stall
        p.Push(burst, 2, Rate / 5, Rate, weights, System.Diagnostics.Stopwatch.GetTimestamp());
        var block = new float[480 * 4];
        p.Fill(block, 480);
        Assert.True(p.TakeStats().Dropped > Rate / 10);
    }

    [Fact]
    public void QuietSourceIsNotSounding()
    {
        var p = new HapticsPlayer(Rate, 4);
        Play(p, new float[Rate / 2 * 2]);
        Assert.False(p.Sounding);
    }

    [Fact]
    public void GameHapticsPlayAsTheyAre()
    {
        var p = new HapticsPlayer(Rate, 4);
        // Four 16-bit channels: speaker silent, actuators at a quarter and a half.
        var pcm = new byte[480 * 8];
        for (var i = 0; i < 480; i++)
        {
            BitConverter.TryWriteBytes(pcm.AsSpan(i * 8 + 4), (short)8192);
            BitConverter.TryWriteBytes(pcm.AsSpan(i * 8 + 6), (short)-16384);
        }
        p.PushPcm16(pcm, 4, 2, 3);
        var block = new float[480 * 4];
        p.Fill(block, 480);
        Assert.Equal(0.25f, block[2], 3);
        Assert.Equal(-0.5f, block[3], 3);
        Assert.True(p.Sounding);
    }

    [Fact]
    public void RumbleIsSynthesizedHeavyLeftLightRight()
    {
        var p = new HapticsPlayer(Rate, 4);
        p.SetRumble(255, 0);
        var block = new float[Rate / 10 * 4];
        p.Fill(block, Rate / 10);
        var (l, r, _) = Peaks(block);
        Assert.InRange(l, 0.7f, 0.85f);
        Assert.Equal(0, r);
        // Rumble alone does not count as sound: the motors can stay with the controller.
        Assert.False(p.Sounding);
    }

    [Fact]
    public void TheCeilingHoldsLoudSoundUnderIt()
    {
        var p = new HapticsPlayer(Rate, 4) { Ceiling = 0.5f, Settings = new HapticsSettings { Gain = 2 } };
        var (l, _, _) = Peaks(Play(p, Sine(100, 1f, Rate / 2)));
        Assert.InRange(l, 0.45f, 0.5f);
    }

    [Fact]
    public void PushAndFillAllocateNothing()
    {
        var p = new HapticsPlayer(Rate, 4);
        var source = Sine(100, 0.5f, 480);
        var weights = HapticsMix.Weights(2, 0);
        var block = new float[480 * 4];
        p.SetRumble(100, 50);
        for (var i = 0; i < 50; i++)
        {
            p.Push(source, 2, 480, Rate, weights, 0);
            p.Fill(block, 480);
        }
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            p.Push(source, 2, 480, Rate, weights, 0);
            p.Fill(block, 480);
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void WhileSoundDrivesTheActuatorsTheMotorFieldsAreUnmarked()
    {
        var o = new OutputState { RumbleLeft = 0x80, RumbleRight = 0x40, AudioHaptics = true };
        var c = new byte[47];
        DualSenseProtocol.WriteCommon(o, c, vibrationV2: false, lightbarSetup: false);
        Assert.Equal(0x0C, c[0]); // triggers only: no compatible vibration, no haptics select
        DualSenseProtocol.WriteCommon(o, c, vibrationV2: true, lightbarSetup: false);
        Assert.Equal(0x0C, c[0]);
        Assert.Equal(0, c[38] & 0x04); // no vibration v2

        o.AudioHaptics = false;
        DualSenseProtocol.WriteCommon(o, c, vibrationV2: false, lightbarSetup: false);
        Assert.Equal(0x0F, c[0]);
    }

    [Fact]
    public void ProfilesKeepTheirHaptics()
    {
        var profile = new Profile
        {
            Haptics = new HapticsSettings { Source = HapticsSource.Device, Device = "{0.0.0.00000000}.{x}", Gain = 1.5, LowPass = 250, Stereo = false },
        };
        var back = ProfileJson.Parse(ProfileJson.Write(profile));
        Assert.Equal(profile.Haptics, back.Haptics);
        Assert.Contains("\"source\": \"Device\"", ProfileJson.Write(profile), StringComparison.Ordinal);

        // Older files have no haptics section: they get the defaults (off).
        var old = ProfileJson.Parse("""{ "schemaVersion": 1, "name": "Old" }""");
        Assert.Equal(new HapticsSettings(), old.Haptics);
        Assert.Null(old.AdaptiveTriggers.L2);

        var triggers = new Profile { AdaptiveTriggers = new AdaptiveTriggerSettings { R2 = new TriggerEffectSettings { Mode = "weapon", Values = [3, 6, 6] } } };
        var parsed = ProfileJson.Parse(ProfileJson.Write(triggers)).AdaptiveTriggers;
        Assert.Null(parsed.L2);
        Assert.Equal("weapon", parsed.R2!.Mode);
        Assert.Equal([3, 6, 6], parsed.R2.Values);
    }

    private static (float Left, float Right) Play(InputHaptics input, HapticsPlayer p, in ControllerState state)
    {
        input.OnInput(state);
        var block = new float[480 * 4];
        p.Fill(block, 480);
        var (l, r, _) = Peaks(block);
        return (l, r);
    }

    [Fact]
    public void ButtonsClickOnTheirOwnSide()
    {
        var p = new HapticsPlayer(Rate, 4);
        var input = new InputHaptics { Player = p, Settings = new HapticsSettings { ButtonClicks = 1 } };
        var (l, r) = Play(input, p, new ControllerState { Buttons = Buttons.Cross });
        Assert.Equal(0, l);
        Assert.True(r > 0.3f, $"{r}");

        (l, r) = Play(input, p, new ControllerState { Buttons = Buttons.Cross | Buttons.DpadUp });
        Assert.True(l > 0.3f && r < 0.3f, $"{l} {r}"); // only the new press clicks; the cross click has faded

        // Held, nothing new: once the click's tail is over, silence.
        Play(input, p, new ControllerState { Buttons = Buttons.Cross | Buttons.DpadUp });
        (l, r) = Play(input, p, new ControllerState { Buttons = Buttons.Cross | Buttons.DpadUp });
        Assert.Equal((0f, 0f), (l, r));
    }

    [Fact]
    public void TriggersTickAsTheyTravelAndSticksBumpAtTheEdge()
    {
        var p = new HapticsPlayer(Rate, 4);
        var input = new InputHaptics { Player = p, Settings = new HapticsSettings { TriggerTicks = 1, StickBumps = 1 } };
        var centred = new ControllerState { LeftX = 128, LeftY = 128, RightX = 128, RightY = 128 };
        Play(input, p, centred);
        var pulled = centred with { };
        pulled.R2 = 60;
        var (l, r) = Play(input, p, pulled);
        Assert.Equal(0, l);
        Assert.True(r > 0.1f, $"{r}");

        var edge = centred;
        edge.LeftX = 255;
        (l, r) = Play(input, p, edge);
        Assert.True(l > 0.1f && r == 0, $"{l} {r}");
    }

    [Fact]
    public void InputHapticsAreQuietWhenOffAndAllocateNothing()
    {
        var p = new HapticsPlayer(Rate, 4);
        var input = new InputHaptics { Player = p };
        Assert.Equal((0f, 0f), Play(input, p, new ControllerState { Buttons = Buttons.Cross }));
        Assert.False(InputHaptics.Wanted(new HapticsSettings()));

        input.Settings = new HapticsSettings { ButtonClicks = 1, TriggerTicks = 1, StickBumps = 1 };
        var a = new ControllerState { Buttons = Buttons.Cross, L2 = 200, LeftX = 255, LeftY = 128, RightX = 128, RightY = 128 };
        var b = new ControllerState { LeftX = 128, LeftY = 128, RightX = 128, RightY = 128 };
        for (var i = 0; i < 20; i++)
        {
            input.OnInput(a);
            input.OnInput(b);
        }
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            input.OnInput(a);
            input.OnInput(b);
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void TheSpectrumShowsWhereTheSoundIs()
    {
        Assert.InRange(Biquad.BandPass(Rate, 100, 1.4).Response(Rate, 100), 0.97, 1.03);
        var p = new HapticsPlayer(Rate, 4);
        Play(p, Sine(100, 0.5f, Rate / 2));
        var bands = new float[HapticsPlayer.SpectrumBands];
        p.TakeSpectrum(bands);
        var loudest = Array.IndexOf(bands, bands.Max());
        Assert.Equal(100, HapticsPlayer.SpectrumFrequencies[loudest]);
        Assert.True(bands[^1] < bands[loudest] / 4, $"{bands[^1]} vs {bands[loudest]}");

        // Taken: the next call starts from silence.
        p.TakeSpectrum(bands);
        Assert.All(bands, b => Assert.Equal(0, b));
    }

    /// <summary>A WAV file in memory: the given fmt fields and raw sample bytes.</summary>
    private static byte[] Wav(ushort tag, ushort channels, int rate, ushort bits, byte[] data, bool extensible = false)
    {
        using var m = new MemoryStream();
        using var w = new BinaryWriter(m);
        var fmtSize = extensible ? 40 : 16;
        w.Write("RIFF"u8);
        w.Write(4 + 8 + fmtSize + 8 + data.Length);
        w.Write("WAVE"u8);
        w.Write("fmt "u8);
        w.Write(fmtSize);
        w.Write(extensible ? (ushort)0xFFFE : tag);
        w.Write(channels);
        w.Write(rate);
        w.Write(rate * channels * bits / 8);
        w.Write((ushort)(channels * bits / 8));
        w.Write(bits);
        if (extensible)
        {
            w.Write((ushort)22);
            w.Write(bits);
            w.Write(3u);
            w.Write(tag);
            w.Write(new byte[14]);
        }
        w.Write("LIST"u8); // a chunk to skip
        w.Write(2);
        w.Write((ushort)0);
        w.Write("data"u8);
        w.Write(data.Length);
        w.Write(data);
        return m.ToArray();
    }

    [Fact]
    public void WavFilesOfEveryCommonEncodingRead()
    {
        var pcm16 = WavFile.Read(Wav(1, 2, 44_100, 16, [0x00, 0x40, 0x00, 0xC0]));
        Assert.Equal((2, 44_100), (pcm16.Channels, pcm16.SampleRate));
        Assert.Equal([0.5f, -0.5f], pcm16.Samples);

        var pcm24 = WavFile.Read(Wav(1, 1, 48_000, 24, [0x00, 0x00, 0xC0]));
        Assert.Equal(-0.5f, pcm24.Samples[0], 4);

        var pcm8 = WavFile.Read(Wav(1, 1, 8_000, 8, [192]));
        Assert.Equal(0.5f, pcm8.Samples[0], 4);

        var f = WavFile.Read(Wav(3, 1, 48_000, 32, BitConverter.GetBytes(0.25f), extensible: true));
        Assert.Equal(0.25f, f.Samples[0]);
    }

    [Fact]
    public void FilesThatCannotPlaySayWhy()
    {
        Assert.Equal("format", Assert.Throws<WavFormatException>(() => WavFile.Read("not a wav file"u8)).Code);
        Assert.Equal("format", Assert.Throws<WavFormatException>(() => WavFile.Read(Wav(2, 1, 48_000, 4, [0]))).Code);
        var long_ = new byte[1000 * 2 * (WavFile.MaxSeconds + 1)];
        Assert.Equal("long", Assert.Throws<WavFormatException>(() => WavFile.Read(Wav(1, 1, 1000, 16, long_))).Code);
    }

    [Theory]
    [InlineData("")]
    [InlineData("a\0b.wav")]
    [InlineData("relative.wav")]
    [InlineData(@"\\server\share\sound.wav")]
    [InlineData(@"\\?\C:\sound.wav")]
    [InlineData(@"C:\Windows\win.ini")]
    public void OnlyLocalWavFilesAreOpened(string path) =>
        Assert.Equal("unreadable", Assert.Throws<WavFormatException>(() => WavFile.Read(path)).Code);

    [Fact]
    public void HugeFilesAndManyChannelsAreRefusedBeforeReading()
    {
        Assert.Equal("format", Assert.Throws<WavFormatException>(() => WavFile.Read(Wav(1, 9, 48_000, 16, new byte[18]))).Code);
        var path = Path.Combine(Path.GetTempPath(), $"sb-huge-{Guid.NewGuid():N}.wav");
        try
        {
            using (var f = File.Create(path))
            {
                f.Write(Wav(1, 4, 48_000, 16, []));
                f.SetLength(WavFile.MaxFileBytes + 1);
            }
            Assert.Equal("long", Assert.Throws<WavFormatException>(() => WavFile.Read(path)).Code);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void AFilePlaysOnTheActuatorsAndEnds()
    {
        var p = new HapticsPlayer(Rate, 4);
        // A DualSense haptics file: four channels, the actuators in 3 and 4.
        var samples = new float[480 * 4];
        for (var i = 0; i < 480; i++) (samples[i * 4 + 2], samples[i * 4 + 3]) = (0.5f, -0.25f);
        p.PlayFile(new WavSound(samples, 4, Rate));
        Assert.True(p.PlayingFile);
        var block = new float[480 * 4];
        p.Fill(block, 480);
        Assert.Equal((0.5f, -0.25f), (block[2], block[3]));
        Assert.Equal(0, block[0]); // nothing on the speaker
        Array.Clear(block);
        p.Fill(block, 480);
        Assert.False(p.PlayingFile);
        Assert.Equal(0, block[2]);
    }
}
