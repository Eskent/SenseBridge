using SenseBridge.Audio;
using SenseBridge.Devices;
using SenseBridge.Haptics;
using SenseBridge.Protocol;
using SenseBridge.Settings;
using SenseBridge.Virtual;
using SenseBridge.Virtual.UsbIp;
using Serilog;

namespace SenseBridge.Host;

/// <summary>
/// The controller's sound in the host (SPEC §10.4, §10.8): for every wired DualSense it opens the controller's own
/// sound device and plays the active profile's haptics source into its actuator channels — what the PC plays, a chosen
/// device, or the haptics a game writes to the virtual DualSense — and speaker sound into the first two: a game's
/// sound for the controller's speaker, and what the PC plays when Settings → sound asks for it. While haptic sound is
/// sounding the output composer leaves the motor fields unmarked and hands it the classic rumble to play as sound
/// instead (PROTOCOL.md §11). One worker thread opens and closes devices; the sound itself runs on the capture and
/// render threads and allocates nothing.
/// </summary>
internal sealed class HapticsService : IDisposable
{
    private static readonly TimeSpan Retry = TimeSpan.FromSeconds(3);

    private readonly LightingService _lighting;
    private readonly Lock _lock = new();
    private readonly Dictionary<int, Slot> _slots = [];
    private readonly List<Slot> _closing = [];
    private readonly AutoResetEvent _wake = new(false);
    private readonly Thread _thread;
    private HapticsSettings _settings = new();
    private SoundSettings _sound = new();
    private volatile int _gameProcess;
    private volatile bool _stopping;

    private sealed class Slot(ControllerSession session)
    {
        public ControllerSession Session { get; } = session;
        public HapticsPlayer? Player;
        public string? PlayerEndpoint;
        public readonly List<(string Key, AudioCapture Capture)> Captures = [];
        public DualSenseDevice? Game;
        public DualSenseDevice? Tapped;
        public bool AudioOn;
        public string? Status = "starting";
        public DateTime RetryAt;
        public bool TestRequested;
        public DateTime TestUntil;
        public WavSound? File;
        public InputHaptics Input { get; } = new();
        public bool TriggerLevels;
    }

    public HapticsService(LightingService lighting)
    {
        _lighting = lighting;
        _thread = new Thread(Work) { IsBackground = true, Name = "SB haptics" };
        _thread.Start();
    }

    /// <summary>
    /// A controller's haptics changed: id and a status, null when sound plays, otherwise <c>off</c>, <c>unsupported</c>
    /// (not a DualSense), <c>bluetooth</c>, <c>no-device</c> (its sound device was not found), <c>channels</c> (not four
    /// channels), <c>no-game</c> (the game source needs the virtual DualSense), <c>failed:</c> + a
    /// <see cref="Diagnostics.FailureCode"/> (the system's message goes to the log).
    /// </summary>
    public event Action<int, string?>? Changed;

    public void Attach(ControllerSession session)
    {
        lock (_lock) _slots[session.Id] = new Slot(session) { Input = { Settings = _settings } };
        _wake.Set();
    }

    /// <summary>Haptics from a controller's own buttons, triggers and sticks, for its input pipeline.</summary>
    public InputHaptics? InputFor(ControllerSession session)
    {
        lock (_lock) return _slots.TryGetValue(session.Id, out var slot) ? slot.Input : null;
    }

    /// <summary>The controller went away: its sound closes on the worker, which owns every device.</summary>
    public void Detach(ControllerSession session)
    {
        lock (_lock)
        {
            if (!_slots.Remove(session.Id, out var slot)) return;
            _closing.Add(slot);
        }
        _wake.Set();
    }

    /// <summary>The active profile's haptics.</summary>
    public void SetSettings(HapticsSettings settings)
    {
        lock (_lock)
        {
            _settings = settings;
            foreach (var slot in _slots.Values)
            {
                slot.RetryAt = default;
                slot.Input.Settings = settings;
            }
        }
        _wake.Set();
    }

    /// <summary>The game that switched the active profile on (0: none): the "one program" source's default.</summary>
    public void SetGameProcess(int processId)
    {
        _gameProcess = processId;
        _wake.Set();
    }

    /// <summary>Where the controllers' sound goes, and whether the PC's sound plays on them too.</summary>
    public void SetSound(SoundSettings sound)
    {
        lock (_lock)
        {
            _sound = sound;
            foreach (var slot in _slots.Values) slot.RetryAt = default;
        }
        _wake.Set();
    }

    /// <summary>A virtual DualSense started (or stopped, null) for a controller: its game sound is the Game source.</summary>
    public void SetGame(ControllerSession session, DualSenseDevice? device)
    {
        lock (_lock)
        {
            if (!_slots.TryGetValue(session.Id, out var slot)) return;
            slot.Game = device;
            slot.RetryAt = default;
        }
        _wake.Set();
    }

    /// <summary>Plays a two-second sweep on a controller's actuators (the window's Test button).</summary>
    public void Test(int controllerId)
    {
        lock (_lock)
        {
            if (_slots.TryGetValue(controllerId, out var slot)) slot.TestRequested = true;
        }
        _wake.Set();
    }

    /// <summary>A file could not be played: controller id and a code (<c>format</c>, <c>long</c>, <c>unreadable</c>).</summary>
    public event Action<int, string>? FileFailed;

    /// <summary>Plays a WAV file on a controller's actuators (the window's File button). Read here, played on the worker.</summary>
    public void PlayFile(int controllerId, string path)
    {
        WavSound sound;
        try
        {
            sound = WavFile.Read(path);
        }
        catch (WavFormatException ex)
        {
            FileFailed?.Invoke(controllerId, ex.Code);
            return;
        }
        catch (Exception ex)
        {
            // Runs on the thread pool: whatever the file does, it must not end the host.
            Log.Warning(ex, "Haptics file could not be read");
            FileFailed?.Invoke(controllerId, "unreadable");
            return;
        }
        lock (_lock)
        {
            if (!_slots.TryGetValue(controllerId, out var slot)) return;
            slot.File = sound;
            slot.TestUntil = DateTime.UtcNow + TimeSpan.FromSeconds(sound.Seconds + 1);
        }
        _wake.Set();
    }

    public string? StatusOf(int controllerId)
    {
        lock (_lock) return _slots.TryGetValue(controllerId, out var slot) ? slot.Status : "off";
    }

    /// <summary>The actuators' spectrum since the last call (zeros when nothing plays).</summary>
    public void TakeSpectrum(int controllerId, Span<float> bands)
    {
        HapticsPlayer? player;
        lock (_lock) player = _slots.TryGetValue(controllerId, out var slot) ? slot.Player : null;
        if (player is null) bands.Clear();
        else player.TakeSpectrum(bands);
    }

    /// <summary>Levels and latency of a controller's haptics since the last call, or null when no sound plays.</summary>
    public HapticsStats? TakeStats(int controllerId)
    {
        HapticsPlayer? player;
        lock (_lock) player = _slots.TryGetValue(controllerId, out var slot) && slot.Status is null ? slot.Player : null;
        return player?.TakeStats();
    }

    private void Work()
    {
        var lastDefaultCheck = DateTime.MinValue;
        string? defaultRender = null;
        var program = 0;
        while (!_stopping)
        {
            bool any;
            lock (_lock) any = _slots.Count > 0 || _closing.Count > 0;
            // Without a controller nothing plays and Windows' sound devices are not asked about: sleep until one comes.
            _wake.WaitOne(any ? 100 : Timeout.Infinite);
            if (_stopping) return;
            var now = DateTime.UtcNow;
            // The PC's sound may move to another device (headphones plugged in): follow it, once a second.
            if (now - lastDefaultCheck > TimeSpan.FromSeconds(1))
            {
                lastDefaultCheck = now;
                defaultRender = AudioEndpoints.DefaultId(AudioFlow.Render, AudioRole.Multimedia);
                HapticsSettings current;
                lock (_lock) current = _settings;
                program = ProgramProcess(current);
            }
            Slot[] slots, closing;
            HapticsSettings settings;
            SoundSettings sound;
            lock (_lock)
            {
                slots = [.. _slots.Values];
                closing = [.. _closing];
                _closing.Clear();
                settings = _settings;
                sound = _sound;
            }
            foreach (var slot in closing) Close(slot);
            foreach (var slot in slots)
            {
                try
                {
                    Reconcile(slot, settings, sound, defaultRender, program, now);
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or NotSupportedException
                                               or System.Runtime.InteropServices.COMException or InvalidCastException)
                {
                    Log.Warning(ex, "Haptics for {Kind} could not start", slot.Session.Kind);
                    Close(slot);
                    SetStatus(slot, ex is NotSupportedException && ex.Message.Contains("channels", StringComparison.Ordinal)
                        ? "channels" : "failed:" + Diagnostics.FailureCode.Of(ex));
                    slot.RetryAt = now + Retry;
                }
            }
        }
    }

    /// <summary>Brings one controller's sound in line with the settings. On the worker.</summary>
    /// <summary>The process whose sound the "one program" source follows, or 0 when it is not running.</summary>
    private int ProgramProcess(HapticsSettings settings)
    {
        if (settings.Source != HapticsSource.App) return 0;
        if (string.IsNullOrWhiteSpace(settings.App)) return _gameProcess;
        var processes = System.Diagnostics.Process.GetProcessesByName(Path.GetFileNameWithoutExtension(settings.App));
        try
        {
            return processes.Length > 0 ? processes[0].Id : 0;
        }
        finally
        {
            foreach (var process in processes) process.Dispose();
        }
    }

    private void Reconcile(Slot slot, HapticsSettings settings, SoundSettings sound, string? defaultRender, int program, DateTime now)
    {
        var session = slot.Session;
        if (slot.TestRequested && slot.TestUntil < now) slot.TestUntil = now + TimeSpan.FromSeconds(2.5);
        // The controller's sound device is needed for haptics, a test, the PC's sound on it, or a game's speaker sound.
        var needed = settings.Source != HapticsSource.Off || now < slot.TestUntil || sound.PcSound || slot.Game is not null ||
                     InputHaptics.Wanted(settings) || settings.HapticsToTriggers;
        string? status = null;
        if (!needed) status = "off";
        else if (session.Kind is not (ControllerKind.DualSense or ControllerKind.DualSenseEdge)) status = "unsupported";
        else if (session.IsSimulated) status = "off";
        else if (session.Transport != Transport.Usb) status = "bluetooth";
        if (status is not null)
        {
            Close(slot);
            SetStatus(slot, status);
            return;
        }
        if (now < slot.RetryAt) return;

        // The sound device went away under us (the controller's sound restarted, its format changed): start over.
        if (slot.Player is { Failed: true } || slot.Captures.Any(c => c.Capture.Failed))
        {
            Log.Information("Haptics: a sound device stopped working; reopening");
            Close(slot);
            slot.RetryAt = now + TimeSpan.FromSeconds(1);
            return;
        }

        // The controller's own sound device: Windows may still be setting it up right after the cable goes in.
        if (slot.Player is null)
        {
            var endpoint = AudioEndpoints.OfController(session.Path, AudioFlow.Render);
            if (endpoint is null)
            {
                SetStatus(slot, "no-device");
                slot.RetryAt = now + Retry;
                return;
            }
            var player = HapticsPlayer.Open(endpoint.Id);
            player.Settings = settings;
            player.SoundStarted += () => _wake.Set();
            slot.Player = player;
            slot.Input.Player = player;
            slot.PlayerEndpoint = endpoint.Id;
            _lighting.SetHaptics(session, player);
        }
        var p = slot.Player;
        if (!ReferenceEquals(p.Settings, settings)) p.Settings = settings;
        if (slot.TestRequested)
        {
            slot.TestRequested = false;
            p.PlayTest(2);
        }
        if (slot.File is { } file)
        {
            slot.File = null;
            p.PlayFile(file);
        }

        // The speaker plays the right channel only: speaker sound goes there as a mono mix (PROTOCOL.md §4.4).
        var headset = sound.Output == SoundOutput.Headset || sound.Output == SoundOutput.Auto && session.GetState().HeadphonesConnected;
        p.SpeakerMono = !headset;

        // The sources: one capture per device, feeding haptics, the speaker or both.
        var haptics = settings.Source switch
        {
            HapticsSource.System => defaultRender,
            HapticsSource.Device => settings.Device,
            HapticsSource.App when program != 0 => ProgramPrefix + program.ToString(System.Globalization.CultureInfo.InvariantCulture),
            _ => null,
        };
        // The PC's sound on the controller, unless the controller already is where the PC plays.
        var speaker = sound.PcSound && defaultRender is not null && !Same(defaultRender, slot.PlayerEndpoint) ? defaultRender : null;
        var want = new List<(string Endpoint, bool Haptics, bool Speaker)>(2);
        if (haptics is not null) want.Add((haptics, true, Same(haptics, speaker)));
        if (speaker is not null && !Same(haptics, speaker)) want.Add((speaker, false, true));
        var keys = want.Select(w => $"{w.Endpoint}|{w.Haptics}|{w.Speaker}").ToList();
        if (!keys.SequenceEqual(slot.Captures.Select(c => c.Key), StringComparer.OrdinalIgnoreCase))
        {
            CloseCaptures(slot);
            var inputs = AudioEndpoints.List(AudioFlow.Capture);
            for (var i = 0; i < want.Count; i++)
            {
                var (endpoint, toHaptics, toSpeaker) = want[i];
                if (endpoint.StartsWith(ProgramPrefix, StringComparison.Ordinal))
                {
                    var pid = int.Parse(endpoint.AsSpan(ProgramPrefix.Length), System.Globalization.CultureInfo.InvariantCulture);
                    slot.Captures.Add((keys[i], p.ListenToProgram(pid)));
                    Log.Information("Haptics follow one program's sound");
                    continue;
                }
                var input = inputs.Any(e => Same(e.Id, endpoint));
                // The controller itself plays the PC's sound: its actuator channels are ours, only its speaker's count.
                var self = Same(endpoint, slot.PlayerEndpoint);
                slot.Captures.Add((keys[i], p.Listen(endpoint, loopback: !input, skipActuators: self, toHaptics, toSpeaker)));
                Log.Information("Controller sound follows {What} ({Use})", input ? "a recording device" : self ? "the controller's own sound" : "what the PC plays",
                    toHaptics && toSpeaker ? "haptics and speaker" : toHaptics ? "haptics" : "speaker");
            }
        }

        // A virtual DualSense: its speaker channels always go on; its actuator channels when they are the source.
        p.GameHaptics = settings.Source == HapticsSource.Game;
        var game = slot.Game;
        if (!ReferenceEquals(game, slot.Tapped))
        {
            if (slot.Tapped is { } old) old.RenderTap = null;
            slot.Tapped = game;
            if (game is not null) p.Follow(game);
        }
        // The triggers follow the haptics' loudness, ten times a second.
        if (settings.HapticsToTriggers)
        {
            var (left, right) = p.TakeSoundLevels();
            _lighting.SetHapticsLevels(session, left, right);
            slot.TriggerLevels = true;
        }
        else if (slot.TriggerLevels)
        {
            _lighting.SetHapticsLevels(session, 0, 0);
            slot.TriggerLevels = false;
        }

        SetStatus(slot, settings.Source switch
        {
            HapticsSource.Off when InputHaptics.Wanted(settings) => null, // the controller's own clicks play
            HapticsSource.Off => "off", // only the test plays
            HapticsSource.Game when game is null => "no-game",
            HapticsSource.App when program == 0 => "no-app",
            _ => null,
        });

        // Motor fields off while sound drives the actuators; back on a second after it stops.
        var sounding = p.Sounding;
        if (sounding != slot.AudioOn)
        {
            slot.AudioOn = sounding;
            _lighting.SetAudioHaptics(session, sounding);
        }
    }

    /// <summary>Marks a capture of one program's sound in the capture list (its process id follows).</summary>
    private const string ProgramPrefix = "process:";

    private static bool Same(string? a, string? b) => a is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static void CloseCaptures(Slot slot)
    {
        foreach (var (_, capture) in slot.Captures) capture.Dispose();
        slot.Captures.Clear();
    }

    private void SetStatus(Slot slot, string? status)
    {
        if (slot.Status == status) return;
        slot.Status = status;
        Changed?.Invoke(slot.Session.Id, status);
    }

    private void Close(Slot slot)
    {
        if (slot.Tapped is { } tapped) tapped.RenderTap = null;
        slot.Tapped = null;
        CloseCaptures(slot);
        if (slot.Player is not null)
        {
            _lighting.SetHaptics(slot.Session, null);
            slot.Input.Player = null;
            if (slot.TriggerLevels) _lighting.SetHapticsLevels(slot.Session, 0, 0);
            slot.TriggerLevels = false;
            slot.Player.Dispose();
            slot.Player = null;
            slot.PlayerEndpoint = null;
        }
        slot.AudioOn = false;
    }

    public void Dispose()
    {
        _stopping = true;
        _wake.Set();
        _thread.Join(2000);
        Slot[] slots;
        lock (_lock)
        {
            slots = [.. _slots.Values, .. _closing];
            _slots.Clear();
            _closing.Clear();
        }
        foreach (var slot in slots) Close(slot);
        _wake.Dispose();
    }
}
