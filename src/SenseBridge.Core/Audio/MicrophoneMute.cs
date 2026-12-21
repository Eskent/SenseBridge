using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Serialization;
using SenseBridge.Recovery;
using Serilog;

namespace SenseBridge.Audio;

/// <summary>The PC's recording devices, as far as muting them goes.</summary>
public interface IMicrophones
{
    /// <summary>The default recording devices (for apps and for calls), without repeats.</summary>
    IReadOnlyList<string> Defaults();

    /// <summary>Muted or not; null when the device is gone.</summary>
    bool? IsMuted(string id);

    bool SetMute(string id, bool muted);
}

/// <summary>
/// The controller's Mute button as the PC's microphone mute (SPEC §10.8): mutes the default recording devices, and
/// unmutes them on the next press. Each mute is written to the rollback journal before it happens (kind
/// <see cref="Kind"/>), so exit, a crash or Panic restore give the microphone back; only devices that SenseBridge
/// muted are unmuted.
/// </summary>
public sealed class MicrophoneMute(IMicrophones microphones, SystemJournal journal) : IRollbackHandler
{
    public const string Kind = "mic-mute";

    private readonly Lock _lock = new();
    private string? _entry;

    string IRollbackHandler.Kind => Kind;

    public bool Muted
    {
        get
        {
            lock (_lock) return _entry is not null;
        }
    }

    /// <summary>Mutes or unmutes. Returns whether the microphone is muted now.</summary>
    public bool Toggle()
    {
        lock (_lock)
        {
            if (_entry is { } entry)
            {
                if (journal.Revert(entry)) _entry = null;
                return _entry is not null;
            }
            var unmuted = microphones.Defaults().Where(id => microphones.IsMuted(id) == false).ToArray();
            if (unmuted.Length == 0) return false;
            // Journal first: a crash right after still unmutes them.
            _entry = journal.Record(Kind, JsonSerializer.Serialize(unmuted, MicrophoneJson.Default.StringArray));
            foreach (var id in unmuted) microphones.SetMute(id, true);
            Log.Information("Microphone muted by the controller ({Count} device(s))", unmuted.Length);
            return true;
        }
    }

    /// <summary>Unmutes what a press muted, if anything (the feature was switched off).</summary>
    public void Release()
    {
        lock (_lock)
        {
            if (_entry is { } entry && journal.Revert(entry)) _entry = null;
        }
    }

    bool IRollbackHandler.Revert(JournalEntry entry)
    {
        var ids = JsonSerializer.Deserialize(entry.Data, MicrophoneJson.Default.StringArray) ?? [];
        foreach (var id in ids)
            if (microphones.IsMuted(id) is not null) microphones.SetMute(id, false);
        Log.Information("Microphone unmuted ({Count} device(s))", ids.Length);
        return true;
    }
}

[JsonSerializable(typeof(string[]))]
internal sealed partial class MicrophoneJson : JsonSerializerContext;

/// <summary>Windows' recording devices through IAudioEndpointVolume: what their own mute in Windows' Sound settings sets.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsMicrophones : IMicrophones
{
    private const uint ClsctxAll = 0x17;
    private static readonly Guid VolumeId = new("5CDF2C82-841E-4546-9722-0CF74078229A");

    public IReadOnlyList<string> Defaults() =>
        [.. new[] { AudioRole.Console, AudioRole.Communications }
            .Select(role => AudioEndpoints.DefaultId(AudioFlow.Capture, role))
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)];

    public bool? IsMuted(string id) => Volume(id) is { } v && v.GetMute(out var muted) == 0 ? muted : null;

    public bool SetMute(string id, bool muted)
    {
        if (Volume(id) is not { } v) return false;
        var context = Guid.Empty;
        return v.SetMute(muted, ref context) >= 0;
    }

    private static IAudioEndpointVolume? Volume(string id)
    {
        if (AudioEndpoints.Device(id) is not { } device) return null;
        var iid = VolumeId;
        return device.Activate(ref iid, ClsctxAll, 0, out var instance) == 0 ? instance as IAudioEndpointVolume : null;
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(nint notify);
        [PreserveSig] int UnregisterControlChangeNotify(nint notify);
        [PreserveSig] int GetChannelCount(out uint count);
        [PreserveSig] int SetMasterVolumeLevel(float level, ref Guid context);
        [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid context);
        [PreserveSig] int GetMasterVolumeLevel(out float level);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
        [PreserveSig] int SetChannelVolumeLevel(uint channel, float level, ref Guid context);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint channel, float level, ref Guid context);
        [PreserveSig] int GetChannelVolumeLevel(uint channel, out float level);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint channel, out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid context);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }
}
