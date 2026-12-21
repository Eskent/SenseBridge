using SenseBridge.Audio;
using SenseBridge.Devices;
using SenseBridge.Haptics;
using SenseBridge.Protocol;
using SenseBridge.Virtual;
using SenseBridge.Virtual.UsbIp;
using Serilog;

namespace SenseBridge.Host;

/// <summary>
/// Haptics from sound in the host (SPEC §10.4): for every wired DualSense it opens the controller's own sound device and
/// plays the active profile's source into the actuator channels — what the PC plays, a chosen device, or the haptics a
/// game writes to the virtual DualSense. While that sound is sounding the output composer leaves the motor fields
/// unmarked and hands it the classic rumble to play as sound instead (PROTOCOL.md §11). One worker thread opens and
/// closes devices; the sound itself runs on the capture and render threads and allocates nothing.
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
    private volatile bool _stopping;

    private sealed class Slot(ControllerSession session)
    {
        public ControllerSession Session { get; } = session;
        public HapticsPlayer? Player;
        public string? PlayerEndpoint;
        public AudioCapture? Capture;
        public string? CaptureEndpoint;
        public DualSenseDevice? Game;
        public DualSenseDevice? Tapped;
        public bool AudioOn;
        public string? Status = "starting";
        public DateTime RetryAt;
        public bool TestRequested;
        public DateTime TestUntil;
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
    /// channels), <c>no-game</c> (the game source needs the virtual DualSense), <c>failed:</c> + the system's message.
    /// </summary>
    public event Action<int, string?>? Changed;

    public void Attach(ControllerSession session)
    {
        lock (_lock) _slots[session.Id] = new Slot(session);
        _wake.Set();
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

    public string? StatusOf(int controllerId)
    {
        lock (_lock) return _slots.TryGetValue(controllerId, out var slot) ? slot.Status : "off";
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
        while (!_stopping)
        {
            _wake.WaitOne(100);
            if (_stopping) return;
            var now = DateTime.UtcNow;
            // The PC's sound may move to another device (headphones plugged in): follow it, once a second.
            if (now - lastDefaultCheck > TimeSpan.FromSeconds(1))
            {
                lastDefaultCheck = now;
                defaultRender = AudioEndpoints.DefaultId(AudioFlow.Render, AudioRole.Multimedia);
            }
            Slot[] slots, closing;
            HapticsSettings settings;
            lock (_lock)
            {
                slots = [.. _slots.Values];
                closing = [.. _closing];
                _closing.Clear();
                settings = _settings;
            }
            foreach (var slot in closing) Close(slot);
            foreach (var slot in slots)
            {
                try
                {
                    Reconcile(slot, settings, defaultRender, now);
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or NotSupportedException
                                               or System.Runtime.InteropServices.COMException or InvalidCastException)
                {
                    Log.Warning(ex, "Haptics for {Kind} could not start", slot.Session.Kind);
                    Close(slot);
                    SetStatus(slot, ex is NotSupportedException && ex.Message.Contains("channels", StringComparison.Ordinal)
                        ? "channels" : "failed:" + ex.Message);
                    slot.RetryAt = now + Retry;
                }
            }
        }
    }

    /// <summary>Brings one controller's sound in line with the settings. On the worker.</summary>
    private void Reconcile(Slot slot, HapticsSettings settings, string? defaultRender, DateTime now)
    {
        var session = slot.Session;
        if (slot.TestRequested && slot.TestUntil < now) slot.TestUntil = now + TimeSpan.FromSeconds(2.5);
        string? status = null;
        if (settings.Source == HapticsSource.Off && now >= slot.TestUntil) status = "off";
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
        if (slot.Player is { Failed: true } || slot.Capture is { Failed: true })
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

        // The source.
        string? listen = settings.Source switch
        {
            HapticsSource.System => defaultRender,
            HapticsSource.Device => settings.Device,
            _ => null,
        };
        if (!string.Equals(listen, slot.CaptureEndpoint, StringComparison.OrdinalIgnoreCase))
        {
            slot.Capture?.Dispose();
            slot.Capture = null;
            slot.CaptureEndpoint = null;
            if (listen is not null)
            {
                var input = AudioEndpoints.List(AudioFlow.Capture).Any(e => string.Equals(e.Id, listen, StringComparison.OrdinalIgnoreCase));
                // The controller itself plays the PC's sound: its actuator channels are ours, only its speaker's count.
                var self = string.Equals(listen, slot.PlayerEndpoint, StringComparison.OrdinalIgnoreCase);
                slot.Capture = p.Listen(listen, loopback: !input, skipActuators: self);
                slot.CaptureEndpoint = listen;
                Log.Information("Haptics follow {What}", input ? "a recording device" : self ? "the controller's own sound" : "what the PC plays");
            }
        }
        var game = settings.Source == HapticsSource.Game ? slot.Game : null;
        if (!ReferenceEquals(game, slot.Tapped))
        {
            if (slot.Tapped is { } old) old.RenderTap = null;
            slot.Tapped = game;
            if (game is not null) p.Follow(game);
        }
        SetStatus(slot, settings.Source switch
        {
            HapticsSource.Off => "off", // only the test plays
            HapticsSource.Game when game is null => "no-game",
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
        slot.Capture?.Dispose();
        slot.Capture = null;
        slot.CaptureEndpoint = null;
        if (slot.Player is not null)
        {
            _lighting.SetHaptics(slot.Session, null);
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
