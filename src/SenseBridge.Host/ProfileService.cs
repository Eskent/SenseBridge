using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using SenseBridge.Devices;
using SenseBridge.Ipc;
using SenseBridge.Lighting;
using SenseBridge.Mapping;
using SenseBridge.Profiles;
using SenseBridge.Settings;
using SenseBridge.Virtual;
using Serilog;

namespace SenseBridge.Host;

/// <summary>
/// The active profile in the host (SPEC §10.7): it maps every controller's input, sets the lighting and how games
/// see the controllers. The user's choice (the window's header or a controller button) is the base profile; a game's
/// profile takes over while the game is in front and stays while it runs, so switching to a browser mid-game does not
/// unplug its controller. When the game exits, the base profile comes back. All decisions run on one worker thread.
/// </summary>
internal sealed class ProfileService : IProfileSwitcher, IDisposable
{
    private const string WindowExe = "SenseBridge.App.exe";

    private readonly ProfileStore _store;
    private readonly LightingService _lighting;
    private readonly HapticsService _haptics;
    private readonly EmulationService _emulation;
    private readonly IInputInjector _injector;
    private readonly Func<bool> _gamepadNavigation;
    private readonly Action _mutePressed;
    private volatile bool _windowInFront;
    private readonly Dictionary<int, (ControllerSession Session, InputPipeline Pipeline)> _controllers = [];
    private readonly ConcurrentQueue<Action> _work = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly Lock _lock = new();
    private readonly Thread _worker;
    private ForegroundWatcher? _foreground;
    private volatile bool _stopping;

    // Requests from read threads: fixed slots, no allocation.
    private ProfileRequest _request;
    private string? _requestId;
    private bool _hasRequest;

    // Worker-thread state.
    private List<(string Id, Profile Profile)> _profiles = [];
    private readonly ProfileState _state = new();
    private string _activeId = Profile.DefaultId;
    private string? _holdReturn;
    private int _gamePid;
    private string? _gameName;
    private Process? _gameProcess;
    private CompiledProfile _compiled = CompiledProfile.Identity;
    private string? _compiledKey;
    private EmulationMode _emulationMode;
    private bool _emulationSuspended;

    public ProfileService(ProfileStore store, LightingService lighting, HapticsService haptics, EmulationService emulation,
        IInputInjector injector, Func<bool> gamepadNavigation, Action mutePressed)
    {
        _mutePressed = mutePressed;
        _store = store;
        _lighting = lighting;
        _haptics = haptics;
        _emulation = emulation;
        _injector = injector;
        _gamepadNavigation = gamepadNavigation;
        _worker = new Thread(Work) { IsBackground = true, Name = "SB profiles" };
    }

    /// <summary>The base profile, the active one, and the game that made it active (exe name) or null.</summary>
    public event Action<string, string, string?>? Changed;

    /// <summary>The host saved a profile file itself (the tray menu): the window has to read the files again.</summary>
    public event Action? Edited;

    /// <summary>Every profile's id and name (blank when the user gave none), for the tray menu.</summary>
    public IReadOnlyList<(string Id, string Name)> Names
    {
        get
        {
            lock (_lock) return [.. _profiles.Select(p => (p.Id, p.Profile.Name))];
        }
    }

    public (string Base, string Active, string? Game) Current
    {
        get
        {
            lock (_lock) return (_state.Active, _activeId, _gameName);
        }
    }

    /// <summary>Loads profiles and applies the chosen one before any controller connects.</summary>
    public void Start()
    {
        Load();
        _activeId = Exists(_state.Active) ? _state.Active : Profile.DefaultId;
        Apply(forceEmulation: false, "start");
        _worker.Start();
        if (OperatingSystem.IsWindows())
        {
            _foreground = new ForegroundWatcher();
            _foreground.Changed += (pid, path) => Post(() => OnForeground(pid, path));
            _foreground.Start();
            var (pid, path) = ForegroundWatcher.Current();
            Post(() => OnForeground(pid, path));
        }
    }

    // ── Controllers ────────────────────────────────────────────────────────

    /// <summary>
    /// Panic restore unplugged every virtual controller: keep them out until the user asks again or another profile
    /// takes over.
    /// </summary>
    public void SuspendEmulation() => Post(() => _emulationSuspended = true);

    /// <summary>A controller connected: it reads through the active profile, and gets its virtual controller.</summary>
    public void Attach(ControllerSession session)
    {
        // A demo session replays recorded presses: it must never type or click on this PC, nor switch profiles.
        var pipeline = session.IsSimulated ? new InputPipeline(new NoInput(), null, _compiled) : new InputPipeline(_injector, this, _compiled);
        lock (_lock) _controllers[session.Id] = (session, pipeline);
        pipeline.KeysPaused = KeysPaused;
        if (!session.IsSimulated) pipeline.Haptics = _haptics.InputFor(session);
        if (!session.IsSimulated) pipeline.MutePressed = _mutePressed;
        session.InputSink = pipeline;
        if (session.IsSimulated) return;
        // On the worker, so a profile switch in between cannot leave the wrong virtual controller behind.
        Post(() =>
        {
            bool attached;
            lock (_lock) attached = _controllers.ContainsKey(session.Id);
            if (attached && !_emulationSuspended && _emulationMode != EmulationMode.Off) _emulation.Set(session, _emulationMode);
        });
    }

    public void Detach(ControllerSession session)
    {
        InputPipeline? pipeline = null;
        lock (_lock)
        {
            if (_controllers.Remove(session.Id, out var c)) pipeline = c.Pipeline;
        }
        if (ReferenceEquals(session.InputSink, pipeline)) session.InputSink = null;
        pipeline?.Dispose();
    }

    /// <summary>Where an emulation session gets its (mapped) input.</summary>
    public void ConnectVirtual(ControllerSession session, IInputSink? sink)
    {
        lock (_lock)
        {
            if (_controllers.TryGetValue(session.Id, out var c)) c.Pipeline.Virtual = sink;
        }
    }

    // ── Requests ───────────────────────────────────────────────────────────

    /// <summary>The user chose a profile in the window: it becomes the base and stays until the next game takes over.</summary>
    public void Choose(string id) => Post(() => SetBase(id, "chosen"));

    /// <summary>
    /// What games see, chosen in the tray menu: saved in the running profile like on the Emulation page, and tried
    /// again even when it is the same (after a failure or Panic restore).
    /// </summary>
    public void SetEmulation(EmulationMode mode) => Post(() =>
    {
        // The file as written, not the restricted copy the host runs: an unconfirmed profile stays unconfirmed.
        if (!_store.TryLoad(_activeId, out var profile))
        {
            if (_activeId != Profile.DefaultId) return;
            profile = new Profile();
        }
        profile.Emulation = mode;
        _store.Save(_activeId, profile);
        Load();
        Apply(forceEmulation: true, "tray menu");
        Edited?.Invoke();
    });

    /// <summary>Profile files changed. <paramref name="forceEmulation"/> retries emulation even if its mode did not change.</summary>
    public void Reload(bool forceEmulation) => Post(() =>
    {
        Load();
        if (!Exists(_activeId)) _activeId = Exists(_state.Active) ? _state.Active : Profile.DefaultId;
        Apply(forceEmulation, "files changed");
    });

    /// <summary>From a controller's read thread (a profile button): no blocking, no allocation.</summary>
    public void Request(ProfileRequest kind, string? profileId)
    {
        lock (_lock)
        {
            _request = kind;
            _requestId = profileId;
            _hasRequest = true;
        }
        _wake.Set();
    }

    private void Post(Action action)
    {
        _work.Enqueue(action);
        _wake.Set();
    }

    private void Work()
    {
        while (!_stopping)
        {
            _wake.WaitOne();
            if (_stopping) return;
            bool has;
            ProfileRequest kind;
            string? id;
            lock (_lock)
            {
                (has, kind, id) = (_hasRequest, _request, _requestId);
                _hasRequest = false;
            }
            try
            {
                if (has) OnRequest(kind, id);
                while (_work.TryDequeue(out var action)) action();
            }
            catch (Exception ex)
            {
                // Whatever a profile holds, its worker thread goes on: an uncaught error here would end the host.
                Log.Error(ex, "Profile change failed");
            }
        }
    }

    private void OnRequest(ProfileRequest kind, string? id)
    {
        switch (kind)
        {
            case ProfileRequest.Switch when id is not null:
                SetBase(id, "controller button");
                break;
            case ProfileRequest.HoldBegin when id is not null && Exists(id) && id != _activeId:
                _holdReturn = _activeId;
                Activate(id, "held");
                break;
            case ProfileRequest.HoldEnd when _holdReturn is not null:
                var back = _holdReturn;
                _holdReturn = null;
                Activate(Exists(back) ? back : _state.Active, "released");
                break;
        }
    }

    private void SetBase(string id, string reason)
    {
        if (!Exists(id)) return;
        _state.Active = id;
        _holdReturn = null;
        ForgetGame();
        SaveState();
        Activate(id, reason);
    }

    // ── Games ──────────────────────────────────────────────────────────────

    /// <summary>Settings were reloaded: gamepad control of the window may have been switched.</summary>
    public void SettingsChanged() => Post(UpdateKeysPaused);

    private bool KeysPaused => _windowInFront && _gamepadNavigation();

    private void UpdateKeysPaused()
    {
        var paused = KeysPaused;
        lock (_lock)
            foreach (var c in _controllers.Values) c.Pipeline.KeysPaused = paused;
    }

    private void OnForeground(int pid, string? path)
    {
        _windowInFront = string.Equals(Path.GetFileName(path), WindowExe, StringComparison.OrdinalIgnoreCase);
        UpdateKeysPaused();
        var match = GameMatch.Find(_profiles, path);
        if (match is not null)
        {
            if (pid == _gamePid && match == _activeId) return;
            WatchGame(pid, path!);
            _holdReturn = null;
            Activate(match, "game " + Path.GetFileName(path));
            return;
        }
        // Another program in front: a running game keeps its profile.
        if (_gamePid != 0 && !GameRunning()) ReturnFromGame("game closed");
    }

    private void WatchGame(int pid, string path)
    {
        ForgetGame();
        _gamePid = pid;
        _haptics.SetGameProcess(pid);
        _gameName = Path.GetFileName(path);
        try
        {
            _gameProcess = Process.GetProcessById(pid);
            _gameProcess.EnableRaisingEvents = true;
            _gameProcess.Exited += (_, _) => Post(() =>
            {
                if (_gamePid == pid) ReturnFromGame("game exited");
            });
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Elevated or already gone: the next foreground change notices it instead.
            _gameProcess?.Dispose();
            _gameProcess = null;
        }
    }

    private bool GameRunning()
    {
        try
        {
            using var p = Process.GetProcessById(_gamePid);
            return !p.HasExited;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private void ReturnFromGame(string reason)
    {
        ForgetGame();
        Activate(Exists(_state.Active) ? _state.Active : Profile.DefaultId, reason);
    }

    private void ForgetGame()
    {
        _gamePid = 0;
        _haptics.SetGameProcess(0);
        _gameName = null;
        _gameProcess?.Dispose();
        _gameProcess = null;
    }

    // ── Applying ───────────────────────────────────────────────────────────

    private void Activate(string id, string reason)
    {
        if (id == _activeId && reason != "chosen")
        {
            RaiseChanged();
            return;
        }
        var changed = id != _activeId;
        _activeId = id;
        Apply(forceEmulation: changed && _emulationSuspended, reason);
    }

    private void Apply(bool forceEmulation, string reason)
    {
        var profile = Find(_activeId);
        // A new compiled profile makes every controller let go of held keys: only when the mapping really changed,
        // not when a lighting edit was saved.
        var key = _activeId + "|" + ProfileJson.Write(profile with
        {
            Name = "",
            Tags = [],
            Games = [],
            Lighting = new LightingSettings(),
            Haptics = new Haptics.HapticsSettings(),
            AdaptiveTriggers = new AdaptiveTriggerSettings(),
        });
        if (key != _compiledKey)
        {
            _compiled = CompiledProfile.Compile(_activeId, profile);
            _compiledKey = key;
        }
        (ControllerSession Session, InputPipeline Pipeline)[] controllers;
        lock (_lock) controllers = [.. _controllers.Values];
        foreach (var c in controllers) c.Pipeline.Profile = _compiled;

        // Same lighting: leave the running animation alone (saving a profile must not restart it).
        var lighting = profile.Lighting.ToParams();
        var current = _lighting.Parameters;
        if (!IpcProtocol.AsBytes(ref lighting).SequenceEqual(IpcProtocol.AsBytes(ref current))) _lighting.SetParameters(lighting);
        _haptics.SetSettings(profile.Haptics);
        _lighting.SetProfileTriggers(Effect(profile.AdaptiveTriggers.L2), Effect(profile.AdaptiveTriggers.R2));
        _lighting.SetRumbleToTriggers(profile.Haptics.RumbleToTriggers);

        var mode = _compiled.Emulation;
        if (forceEmulation) _emulationSuspended = false;
        if ((mode != _emulationMode || forceEmulation) && !_emulationSuspended)
        {
            _emulationMode = mode;
            foreach (var c in controllers)
                if (!c.Session.IsSimulated || mode == EmulationMode.Off) _emulation.Set(c.Session, mode);
        }

        _state.LastUsed[_activeId] = DateTimeOffset.UtcNow;
        SaveState();
        Log.Information("Profile {Id} active ({Reason}): emulation {Mode}, {Changes}", _activeId, reason, mode,
            _compiled.IsIdentity ? "no mapping" : "mapping on");
        RaiseChanged();
    }

    /// <summary>A profile's trigger effect as the controller gets it; null for none or one that cannot be built.</summary>
    private static Protocol.TriggerEffect? Effect(TriggerEffectSettings? s)
    {
        if (s is null || s.Mode == "off") return null;
        var e = Protocol.TriggerEffect.Off;
        if (Triggers.TriggerModes.TryBuild(s.Mode, s.Values, ref e)) return e;
        Log.Warning("Trigger effect {Mode} in the profile cannot be built; ignored", s.Mode);
        return null;
    }

    private void RaiseChanged()
    {
        var (b, a, g) = Current;
        Changed?.Invoke(b, a, g);
    }

    private void Load()
    {
        // An imported profile runs without keys, mouse, macros and games until the user confirms it in the window.
        var profiles = _store.LoadAll().Select(p => (p.Id, ProfileSafety.Restrict(p.Profile))).ToList();
        if (!profiles.Any(p => p.Id == Profile.DefaultId)) profiles.Insert(0, (Profile.DefaultId, new Profile()));
        var state = _store.LoadState();
        lock (_lock)
        {
            _profiles = profiles;
            _state.Active = state.Active;
            foreach (var (id, at) in state.LastUsed) _state.LastUsed.TryAdd(id, at);
        }
    }

    private bool Exists(string id) => _profiles.Any(p => p.Id == id);

    private Profile Find(string id) => _profiles.FirstOrDefault(p => p.Id == id).Profile ?? _profiles[0].Profile;

    private void SaveState()
    {
        try
        {
            ProfileState copy;
            lock (_lock) copy = new ProfileState { Active = _state.Active, LastUsed = new(_state.LastUsed) };
            _store.SaveState(copy);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning(ex, "Profile state could not be saved");
        }
    }

    public void Dispose()
    {
        _stopping = true;
        _wake.Set();
        _foreground?.Dispose();
        _worker.Join(2000);
        lock (_lock)
        {
            foreach (var c in _controllers.Values)
            {
                if (ReferenceEquals(c.Session.InputSink, c.Pipeline)) c.Session.InputSink = null;
                c.Pipeline.Dispose();
            }
            _controllers.Clear();
        }
        ForgetGame();
        _wake.Dispose();
    }
}
