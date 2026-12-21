using SenseBridge.Audio;
using SenseBridge.Haptics;
using SenseBridge.Protocol;
using SenseBridge.Protocol.DualSense;
using SenseBridge.Recovery;

namespace SenseBridge.Tests;

/// <summary>The controller's speaker, headset and the Mute button as the PC's microphone mute (SPEC §10.8).</summary>
public sealed class SoundTests : IDisposable
{
    private readonly string _journalPath = Path.Combine(Path.GetTempPath(), $"sb-journal-{Guid.NewGuid():N}.json");

    private static byte[] Common(in OutputState o)
    {
        var c = new byte[47];
        DualSenseProtocol.WriteCommon(o, c, vibrationV2: false, lightbarSetup: false);
        return c;
    }

    [Fact]
    public void SpeakerRouteSetsPathVolumeAndPreamp()
    {
        var c = Common(new OutputState { Sound = SoundRoute.Speaker, SpeakerVolume = 100, HeadsetVolume = 50 });
        Assert.Equal(0x20 | 0x80, c[0] & 0xF0); // speaker volume | audio control
        Assert.Equal(0x80, c[1] & 0x80);        // audio control 2
        Assert.Equal(0x64, c[5]);               // the top of the accepted range
        Assert.Equal(0x30, c[7]);               // path 3: the right channel to the speaker
        Assert.Equal(0x02, c[37]);              // preamp +6 dB

        c = Common(new OutputState { Sound = SoundRoute.Speaker, SpeakerVolume = 1 });
        Assert.Equal(0x3D, c[5]);               // the bottom of the accepted range
    }

    [Fact]
    public void HeadsetRouteSilencesTheSpeaker()
    {
        var c = Common(new OutputState { Sound = SoundRoute.Headset, HeadsetVolume = 100 });
        Assert.Equal(0x10 | 0x20 | 0x80, c[0] & 0xF0);
        Assert.Equal(0x7F, c[4]);
        Assert.Equal(0, c[5]);
        Assert.Equal(0, c[7]);
        Assert.Equal(0, c[1] & 0x80);
    }

    [Fact]
    public void SpeakerAtZeroIsMuted()
    {
        var c = Common(new OutputState { Sound = SoundRoute.Speaker, SpeakerVolume = 0 });
        Assert.Equal(0x80, c[0] & 0xF0); // audio control only
        Assert.Equal(0, c[7]);
    }

    [Fact]
    public void UntouchedSendsNoAudioFields()
    {
        var c = Common(new OutputState { SpeakerVolume = 80, HeadsetVolume = 80 });
        Assert.Equal(0, c[0] & 0xF0);
        Assert.Equal(0, c[1] & 0x80);
        Assert.Equal(0, c[4] | c[5] | c[7] | c[37]);
    }

    private sealed class FakeMicrophones : IMicrophones
    {
        public Dictionary<string, bool> Muted { get; } = new() { ["mic"] = false, ["chat"] = true };
        public IReadOnlyList<string> Defaults() => [.. Muted.Keys];
        public bool? IsMuted(string id) => Muted.TryGetValue(id, out var m) ? m : null;

        public bool SetMute(string id, bool muted)
        {
            if (!Muted.ContainsKey(id)) return false;
            Muted[id] = muted;
            return true;
        }
    }

    private MicrophoneMute Mute(FakeMicrophones mics, out SystemJournal journal)
    {
        journal = new SystemJournal(_journalPath);
        var mute = new MicrophoneMute(mics, journal);
        journal.RegisterHandler(mute);
        return mute;
    }

    [Fact]
    public void APressMutesAndJournalsTheNextUnmutes()
    {
        var mics = new FakeMicrophones();
        var mute = Mute(mics, out var journal);

        Assert.True(mute.Toggle());
        Assert.True(mics.Muted["mic"]);
        Assert.Single(journal.Entries);

        Assert.False(mute.Toggle());
        Assert.False(mics.Muted["mic"]);
        Assert.True(mics.Muted["chat"]); // muted before: left alone
        Assert.Empty(journal.Entries);
    }

    [Fact]
    public void ACrashLeavesTheMicrophoneToTheNextStart()
    {
        var mics = new FakeMicrophones();
        Mute(mics, out _).Toggle();

        // The next run (or Panic restore) undoes what is left.
        var nextRun = new SystemJournal(_journalPath);
        nextRun.RegisterHandler(new MicrophoneMute(mics, nextRun));
        Assert.Equal((1, 0), nextRun.RevertAll("test"));
        Assert.False(mics.Muted["mic"]);
        Assert.True(mics.Muted["chat"]);
    }

    [Fact]
    public void NothingToMuteChangesNothing()
    {
        var mics = new FakeMicrophones();
        mics.Muted["mic"] = true;
        var mute = Mute(mics, out var journal);
        Assert.False(mute.Toggle());
        Assert.Empty(journal.Entries);
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void SpeakerSoundGoesToTheFirstTwoChannelsAsMonoForTheSpeaker()
    {
        var p = new HapticsPlayer(48_000, 4) { SpeakerMono = true };
        var left = new float[480 * 2];
        for (var i = 0; i < 480; i++) left[i * 2] = 0.5f; // left channel only
        p.PushSpeaker(left, 2, 480, 48_000, HapticsMix.Weights(2, 0));
        var block = new float[480 * 4];
        p.Fill(block, 480);
        Assert.Equal(0.25f, block[0], 3);
        Assert.Equal(0.25f, block[1], 3);
        Assert.Equal(0, block[2]);
        Assert.False(p.Sounding); // speaker sound leaves the motors alone
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void AGamesSpeakerSoundPlaysEvenWhenItsHapticsAreNotTheSource()
    {
        var p = new HapticsPlayer(48_000, 4) { GameHaptics = false, SpeakerMono = false };
        var pcm = new byte[480 * 8];
        for (var i = 0; i < 480; i++)
        {
            BitConverter.TryWriteBytes(pcm.AsSpan(i * 8), (short)16384);     // speaker left
            BitConverter.TryWriteBytes(pcm.AsSpan(i * 8 + 4), (short)16384); // actuator left
        }
        p.PushPcm16(pcm, 4, 2, 3);
        var block = new float[480 * 4];
        p.Fill(block, 480);
        Assert.Equal(0.5f, block[0], 3);
        Assert.Equal(0, block[2]);
        Assert.False(p.Sounding);
    }

    public void Dispose()
    {
        if (File.Exists(_journalPath)) File.Delete(_journalPath);
    }
}
