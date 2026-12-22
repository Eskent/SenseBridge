using System.Diagnostics;
using SenseBridge.Devices;
using SenseBridge.Haptics;
using SenseBridge.Lighting;
using SenseBridge.Protocol;
using SenseBridge.Settings;
using SenseBridge.Threading;
using SenseBridge.Virtual;

namespace SenseBridge.Host;

/// <summary>
/// Composes what each controller shows: the output the window (or later an API) asked for, the rumble a game sends to
/// a virtual controller standing in for it, and lightbar, player LEDs and mute LED from the lighting settings. It is the only writer of every session's output, so the window,
/// the lighting animation and future sources never race. Animated scenes tick at 60 Hz; static ones cost nothing.
/// Runs in the host, so lights keep animating while the window is closed. The tick allocates nothing.
/// </summary>
internal sealed class LightingService : IDisposable
{
    private const double TickMs = 1000.0 / 60;

    private readonly Lock _lock = new();
    private readonly Dictionary<int, Slot> _slots = [];
    private readonly AutoResetEvent _wake = new(false);
    private readonly long _start = Stopwatch.GetTimestamp();
    private readonly Thread _thread;
    private LightingEngine _engine;
    private SoundSettings _sound = new();
    private bool _micMuted;
    private TriggerEffect _profileL2, _profileR2;
    private bool _hasProfileL2, _hasProfileR2;
    private bool _rumbleToTriggers;
    private volatile bool _stopping;

    private sealed class Slot(ControllerSession session)
    {
        public ControllerSession Session { get; } = session;
        public OutputState Requested = session.GetOutput();
        public OutputState Sent;
        public bool HasSent;
        public byte GameLeft, GameRight;
        public bool Clicking;

        /// <summary>What a game set through a virtual DualSense; each part stays until the game changes it.</summary>
        public DualSenseGameOutput Game;
        public bool HasGameLightbar;
        public byte GameR, GameG, GameB;
        public LightingEngine.Channel Channel;

        /// <summary>Haptics from sound on this controller, and whether that sound is driving the actuators now.</summary>
        public HapticsPlayer? Haptics;
        public bool AudioHaptics;
        public bool Headphones;
        public float HapticLeft, HapticRight;
    }

    public LightingService(in LightingParams parameters)
    {
        _engine = new LightingEngine(parameters);
        _thread = new Thread(Loop) { IsBackground = true, Name = "SB lighting" };
        _thread.Start();
    }

    public LightingParams Parameters
    {
        get
        {
            lock (_lock) return _engine.Parameters;
        }
    }

    public void Attach(ControllerSession session)
    {
        lock (_lock)
        {
            var slot = new Slot(session);
            _slots[session.Id] = slot;
            Compose(slot, Now());
        }
        _wake.Set();
    }

    public void Detach(ControllerSession session)
    {
        lock (_lock) _slots.Remove(session.Id);
        _wake.Set();
    }

    /// <summary>Output requested by the window: rumble and triggers pass through, lights come from the scene.</summary>
    public void SetRequested(ControllerSession session, in OutputState output)
    {
        lock (_lock)
        {
            if (!_slots.TryGetValue(session.Id, out var slot)) return;
            slot.Requested = output;
            Compose(slot, Now());
        }
    }

    /// <summary>Rumble from a game through the virtual controller (Phase 4). The stronger of it and the window's wins.</summary>
    public void SetGameRumble(ControllerSession session, byte left, byte right) => WithSlot(session, slot =>
    {
        slot.GameLeft = left;
        slot.GameRight = right;
    });

    /// <summary>A DualShock 4 game set the lightbar: it shows instead of the scene's colour while emulation runs.</summary>
    public void SetGameLightbar(ControllerSession session, byte r, byte g, byte b) => WithSlot(session, slot =>
    {
        slot.HasGameLightbar = true;
        (slot.GameR, slot.GameG, slot.GameB) = (r, g, b);
    });

    /// <summary>A light tick for the window's gamepad control (SPEC §8.10): the small motor for 25 ms.</summary>
    public void Click(ControllerSession session)
    {
        WithSlot(session, slot => slot.Clicking = true);
        _ = Task.Delay(25).ContinueWith(_ => WithSlot(session, slot => slot.Clicking = false), TaskScheduler.Default);
    }

    /// <summary>A game wrote to the virtual DualSense: its triggers, lights and rumble take over from the scene.</summary>
    public void SetGameDualSense(ControllerSession session, in DualSenseGameOutput game)
    {
        var g = game;
        WithSlot(session, slot =>
        {
            ref var s = ref slot.Game;
            if (g.HasRumble) (slot.GameLeft, slot.GameRight) = (g.RumbleLeft, g.RumbleRight);
            if (g.HasLeftTrigger) (s.HasLeftTrigger, s.LeftTrigger) = (true, g.LeftTrigger);
            if (g.HasRightTrigger) (s.HasRightTrigger, s.RightTrigger) = (true, g.RightTrigger);
            if (g.HasLightbar) (s.HasLightbar, s.LightbarR, s.LightbarG, s.LightbarB) = (true, g.LightbarR, g.LightbarG, g.LightbarB);
            if (g.HasPlayerLeds) (s.HasPlayerLeds, s.PlayerLeds) = (true, g.PlayerLeds);
            if (g.HasMuteLed) (s.HasMuteLed, s.MuteLed) = (true, g.MuteLed);
        });
    }

    /// <summary>Haptics from sound started (or stopped, null) on a wired controller.</summary>
    public void SetHaptics(ControllerSession session, HapticsPlayer? player) => WithSlot(session, slot =>
    {
        slot.Haptics = player;
        if (player is null) slot.AudioHaptics = false;
    });

    /// <summary>
    /// Sound drives the actuators now (or stopped a second ago): the motor fields stay unmarked meanwhile, or the
    /// controller would ignore the sound, and classic rumble plays through the sound instead (PROTOCOL.md §11).
    /// </summary>
    public void SetAudioHaptics(ControllerSession session, bool on) => WithSlot(session, slot => slot.AudioHaptics = on && slot.Haptics is not null);

    /// <summary>The active profile's trigger effects (null: none): they hold while the window and games ask for none.</summary>
    public void SetProfileTriggers(TriggerEffect? l2, TriggerEffect? r2) => All(() =>
    {
        (_hasProfileL2, _profileL2) = (l2.HasValue, l2 ?? default);
        (_hasProfileR2, _profileR2) = (r2.HasValue, r2 ?? default);
    });

    /// <summary>The triggers vibrate with the composed rumble (the active profile's haptics settings).</summary>
    public void SetRumbleToTriggers(bool on) => All(() => _rumbleToTriggers = on);

    /// <summary>How loud the haptics are now, 0–1 per side: the triggers vibrate with it (zero: they stop).</summary>
    public void SetHapticsLevels(ControllerSession session, float left, float right) => WithSlot(session, slot =>
    {
        slot.HapticLeft = left;
        slot.HapticRight = right;
    });

    /// <summary>Where the controllers' sound goes and how loud (Settings → sound).</summary>
    public void SetSound(SoundSettings sound) => All(() => _sound = sound);

    /// <summary>The Mute button muted the PC's microphone: every mute light shows it.</summary>
    public void SetMicMuted(bool muted) => All(() => _micMuted = muted);

    private void All(Action change)
    {
        lock (_lock)
        {
            change();
            var now = Now();
            foreach (var slot in _slots.Values) Compose(slot, now);
        }
    }

    /// <summary>Emulation ended: no more game rumble, lightbar or triggers.</summary>
    public void ClearGame(ControllerSession session) => WithSlot(session, slot =>
    {
        slot.GameLeft = slot.GameRight = 0;
        slot.HasGameLightbar = false;
        slot.Game = default;
    });

    private void WithSlot(ControllerSession session, Action<Slot> change)
    {
        lock (_lock)
        {
            if (!_slots.TryGetValue(session.Id, out var slot)) return;
            change(slot);
            Compose(slot, Now());
        }
    }

    public void SetParameters(in LightingParams parameters)
    {
        var engine = new LightingEngine(parameters);
        lock (_lock)
        {
            _engine = engine;
            var now = Now();
            foreach (var slot in _slots.Values)
            {
                slot.Channel = default;
                Compose(slot, now);
            }
        }
        _wake.Set();
    }

    private void Loop()
    {
        using var timer = new HighResolutionTimer();
        var next = Stopwatch.GetTimestamp();
        while (!_stopping)
        {
            bool animate, any;
            lock (_lock)
            {
                any = _slots.Count > 0;
                animate = _engine.IsAnimated && any;
            }
            if (!animate)
            {
                // Four times a second: a headset plugged into the controller moves its sound (Settings → sound: auto).
                // Without a controller there is nothing to watch: sleep until one comes.
                _wake.WaitOne(any ? 250 : Timeout.Infinite);
                lock (_lock)
                {
                    var now = Now();
                    foreach (var slot in _slots.Values)
                        if (slot.Session.GetState().HeadphonesConnected != slot.Headphones) Compose(slot, now);
                }
                next = Stopwatch.GetTimestamp();
                continue;
            }

            next += (long)(TickMs * Stopwatch.Frequency / 1000);
            var due = (next - Stopwatch.GetTimestamp()) * 1000.0 / Stopwatch.Frequency;
            if (due > 0) timer.Wait(due);
            else if (due < -100) next = Stopwatch.GetTimestamp(); // fell far behind (sleep, debugger): do not catch up

            lock (_lock)
            {
                var now = Now();
                foreach (var slot in _slots.Values) Compose(slot, now);
            }
        }
    }

    /// <summary>Applies the scene on top of the requested output and sends it if anything changed. Under the lock.</summary>
    private void Compose(Slot slot, double now)
    {
        var output = slot.Requested;
        output.RumbleLeft = Math.Max(output.RumbleLeft, slot.GameLeft);
        output.RumbleRight = Math.Max(output.RumbleRight, slot.GameRight);
        if (slot.Clicking) output.RumbleRight = Math.Max(output.RumbleRight, (byte)90);
        var (heavy, light) = (output.RumbleLeft, output.RumbleRight);
        if (slot.Haptics is { } haptics)
        {
            haptics.SetRumble(slot.AudioHaptics ? output.RumbleLeft : (byte)0, slot.AudioHaptics ? output.RumbleRight : (byte)0);
            if (slot.AudioHaptics)
            {
                output.AudioHaptics = true;
                output.RumbleLeft = output.RumbleRight = 0;
            }
        }
        _engine.Apply(now, slot.Session.GetState(), ref slot.Channel, ref output);
        if (slot.HasGameLightbar) (output.LightbarR, output.LightbarG, output.LightbarB) = (slot.GameR, slot.GameG, slot.GameB);
        // The profile's triggers, unless the window (Lab) asks for an effect of its own; a game's win over both.
        if (_hasProfileL2 && IsOff(output.LeftTrigger)) output.LeftTrigger = _profileL2;
        if (_hasProfileR2 && IsOff(output.RightTrigger)) output.RightTrigger = _profileR2;
        // Rumble, or else the haptics' loudness, as trigger vibration (the profile's haptics settings).
        if (_rumbleToTriggers && (heavy > 0 || light > 0))
        {
            TriggerVibration(ref output.LeftTrigger, heavy / 255f, 30);
            TriggerVibration(ref output.RightTrigger, light / 255f, 45);
        }
        else if (slot.HapticLeft > 0.05f || slot.HapticRight > 0.05f)
        {
            TriggerVibration(ref output.LeftTrigger, slot.HapticLeft, 35);
            TriggerVibration(ref output.RightTrigger, slot.HapticRight, 35);
        }
        ref readonly var game = ref slot.Game;
        if (game.HasLeftTrigger) output.LeftTrigger = game.LeftTrigger;
        if (game.HasRightTrigger) output.RightTrigger = game.RightTrigger;
        if (game.HasLightbar) (output.LightbarR, output.LightbarG, output.LightbarB) = (game.LightbarR, game.LightbarG, game.LightbarB);
        if (game.HasPlayerLeds) output.PlayerLeds = game.PlayerLeds;
        if (game.HasMuteLed) output.MuteLed = game.MuteLed;
        if (_micMuted) output.MuteLed = MuteLed.On;
        ComposeSound(slot, ref output);
        if (slot.HasSent && Same(output, slot.Sent)) return;
        slot.Sent = output;
        slot.HasSent = true;
        try
        {
            if (slot.Session.IsConnected) slot.Session.SetOutput(output);
        }
        catch (ObjectDisposedException)
        {
            // Unplugged between the check and the write; Detach follows.
        }
    }

    private static bool IsOff(in TriggerEffect e) => e[0] is 0x00 or 0x05;

    /// <summary>A trigger vibrating along its whole travel at a level of 0–1 (below a step: left as it is).</summary>
    private static void TriggerVibration(ref TriggerEffect e, float level, int hz)
    {
        var amplitude = (int)MathF.Round(Math.Clamp(level, 0, 1) * 8);
        if (amplitude > 0) Triggers.TriggerEffects.Vibration(ref e, 0, amplitude, hz);
    }

    /// <summary>The sound route and volumes for a wired DualSense (PROTOCOL.md §4.4).</summary>
    private void ComposeSound(Slot slot, ref OutputState output)
    {
        var session = slot.Session;
        slot.Headphones = session.GetState().HeadphonesConnected;
        if (session.Kind is not (ControllerKind.DualSense or ControllerKind.DualSenseEdge) || session.Transport != Transport.Usb) return;
        output.Sound = _sound.Output switch
        {
            SoundOutput.Auto => slot.Headphones ? SoundRoute.Headset : SoundRoute.Speaker,
            SoundOutput.Speaker => SoundRoute.Speaker,
            SoundOutput.Headset => SoundRoute.Headset,
            _ => SoundRoute.Untouched,
        };
        output.SpeakerVolume = (byte)Math.Clamp(_sound.SpeakerVolume, 0, 100);
        output.HeadsetVolume = (byte)Math.Clamp(_sound.HeadsetVolume, 0, 100);
    }

    private static bool Same(in OutputState a, in OutputState b) =>
        a.LightbarR == b.LightbarR && a.LightbarG == b.LightbarG && a.LightbarB == b.LightbarB &&
        a.PlayerLeds == b.PlayerLeds && a.MuteLed == b.MuteLed &&
        a.RumbleLeft == b.RumbleLeft && a.RumbleRight == b.RumbleRight &&
        a.LeftTrigger.SequenceEquals(b.LeftTrigger) && a.RightTrigger.SequenceEquals(b.RightTrigger) &&
        a.AudioHaptics == b.AudioHaptics && a.Sound == b.Sound && a.SpeakerVolume == b.SpeakerVolume &&
        a.HeadsetVolume == b.HeadsetVolume;

    private double Now() => Stopwatch.GetElapsedTime(_start).TotalSeconds;

    public void Dispose()
    {
        _stopping = true;
        _wake.Set();
        _thread.Join(500);
        _wake.Dispose();
    }
}
