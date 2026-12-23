using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime;
using SenseBridge.Devices;
using SenseBridge.Diagnostics;
using SenseBridge.Ipc;
using SenseBridge.Lighting;
using SenseBridge.Logging;
using SenseBridge.Mapping;
using SenseBridge.Profiles;
using SenseBridge.Protocol;
using SenseBridge.Recovery;
using SenseBridge.Settings;
using SenseBridge.Threading;
using SenseBridge.Virtual;
using Serilog;

namespace SenseBridge.Host;

/// <summary>
/// The background process (ARCHITECTURE.md "Two processes"): owns devices, real-time threads, recording,
/// diagnostics and the rollback journal, and serves one UI client over a named pipe.
/// Steady-state work allocates nothing, so the GC never stalls the real-time threads.
/// </summary>
internal sealed class HostService : IDisposable
{
    private const double SendPeriodMs = 1000.0 / 60;
    private const int StatsEveryTicks = 6;   // 10 Hz
    private const int PerfEveryTicks = 30;   // 2 Hz

    private readonly DeviceManager _manager;
    private readonly LightingService _lighting;
    private readonly HapticsService _haptics;
    private readonly MicService _mic;
    private readonly EmulationService _emulation;
    private readonly ProfileService _profiles;
    private readonly SystemJournal _journal;
    private readonly HidHideService _hidHide;
    private readonly Dictionary<int, string> _failedEmulation = [];
    private readonly SenseBridge.Audio.MicrophoneMute _microphone;
    private bool _detached;
    private readonly Lock _attentionLock = new();
    private readonly Dictionary<string, (NoticeKind Kind, string? Text, string? Path)> _attention = [];
    private IReadOnlyList<string> _hiddenByOthers = [];
    private bool _hiddenByOthersAnswered;
    private System.Threading.Timer? _hidHideRetry;
    private readonly SettingsStore _settings;
    private readonly ProcessMetrics _metrics = new();
    private readonly FrameWriter _eventWriter = new();
    private readonly FrameWriter _welcomeWriter = new();
    private readonly Lock _eventLock = new();
    private readonly byte[] _hex = new byte[ReportRing.SlotSize];
    private readonly float[] _spectrum = new float[Haptics.HapticsPlayer.SpectrumBands];
    private readonly CancellationTokenSource _cts = new();
    private readonly Dictionary<int, int> _sentVersions = [];
    private readonly Dictionary<int, int> _sentOutputVersions = [];
    private Thread? _serverThread;
    private Thread? _senderThread;
    private volatile IpcConnection? _client;

    /// <summary>Set while a window is connected: without one the send loop sleeps instead of ticking 60 times a second.</summary>
    private readonly ManualResetEventSlim _clientReady = new(false);

    /// <summary>Set unless the window said it is minimised: the send loop rests meanwhile.</summary>
    private readonly ManualResetEventSlim _windowShown = new(true);
    private SessionRecorder? _recorder;
    private RealtimeTicker? _probe;

    public HostService(SettingsStore settings, ProfileStore profiles, SystemJournal journal, HidHideService hidHide,
        SenseBridge.Audio.MicrophoneMute microphone, string? demoFile, bool crashed, int rolledBack)
    {
        _settings = settings;
        _journal = journal;
        _hidHide = hidHide;
        _microphone = microphone;
        hidHide.RestoreBlocked += OnHidHideBlocked;
        // A guard watches while there are changes to undo (a demo host makes none).
        if (demoFile is null) journal.Recorded += OnRecorded;
        DemoFile = demoFile;
        Crashed = crashed;
        RolledBack = rolledBack;
        _lighting = new LightingService(new LightingSettings().ToParams());
        _lighting.SetSound(settings.Current.Sound);
        _mic = new MicService(microphone, _lighting, () => _settings.Current.Sound.MuteButtonMutesMic);
        _mic.Changed += muted => SendEvent(w => w.Begin(MessageType.Microphone).Bool(muted));
        _haptics = new HapticsService(_lighting);
        _haptics.SetSound(settings.Current.Sound);
        _haptics.Changed += (id, status) => SendEvent(w => w.Begin(MessageType.Haptics).I32(id).Str(status));
        _haptics.FileFailed += (_, code) => SendNotice(NoticeKind.Error, "haptics-file", code, null);
        _emulation = new EmulationService(hidHide, _lighting, (s, sink) => _profiles!.ConnectVirtual(s, sink), _haptics.SetGame);
        _emulation.Changed += (id, mode, hidden, error) =>
        {
            // A start that failed (HidHide busy, no usbip-win2) is told again to a window that connects later.
            lock (_failedEmulation)
            {
                if (mode == EmulationMode.Off && error is not null and not "demo") _failedEmulation[id] = error;
                else _failedEmulation.Remove(id);
            }
            SendEvent(w => w.Begin(MessageType.Emulation).I32(id).U8((byte)mode).Bool(hidden).Str(error));
            // Without a window to say so, the tray does (a note about HidHide missing is no failure).
            if (_client is null && mode == EmulationMode.Off && error is not null and not "demo" and not "hidhide-missing")
                EmulationFailed?.Invoke();
        };
        IInputInjector injector = OperatingSystem.IsWindows() ? new SendInputInjector() : new NoInput();
        _profiles = new ProfileService(profiles, _lighting, _haptics, _emulation, injector, () => _settings.Current.General.GamepadNavigation,
            _mic.Pressed);
        _profiles.Changed += (baseId, active, game) =>
            SendEvent(w => w.Begin(MessageType.Profile).Str(baseId).Str(active).Str(game));
        _profiles.Edited += () => SendEvent(w => w.Begin(MessageType.ProfilesEdited));
        _manager = demoFile is null ? new DeviceManager() : new DeviceManager([new SimulatedDeviceSource(demoFile)]);
        _manager.Connected += OnConnected;
        _manager.Disconnected += OnDisconnected;
        // The window words the message in the user's language; the device name travels in the path field.
        _manager.OpenFailed += (info, msg) => SendNotice(NoticeKind.Error, "open-failed", msg,
            $"{SonyIds.KindOf(info.ProductId)} ({info.BusType})");
    }

    public string? DemoFile { get; }
    public bool Crashed { get; }
    public int RolledBack { get; }
    public bool HasClient => _client is not null;

    /// <summary>Raised after settings were reloaded (the tray follows the interface language).</summary>
    public event Action? SettingsReloaded;

    /// <summary>Raised when the UI asked the whole app to quit.</summary>
    public event Action? QuitRequested;

    /// <summary>The window closed to the tray for the first time: the tray icon should say SenseBridge keeps running.</summary>
    public event Action? TrayHintRequested;

    /// <summary>A quit was asked for, perhaps before anyone listened to <see cref="QuitRequested"/> (the tray subscribes late).</summary>
    public bool QuitPending { get; private set; }

    private void RequestQuit()
    {
        QuitPending = true;
        QuitRequested?.Invoke();
    }

    public IReadOnlyList<ControllerSession> Sessions => _manager.Sessions;

    public void Start()
    {
        _profiles.Start(); // lighting and mapping are ready before the first controller connects
        _manager.Start();
        _serverThread = new Thread(ServeLoop) { IsBackground = true, Name = "SB ipc server" };
        _serverThread.Start();
        _senderThread = new Thread(SendLoop) { IsBackground = true, Name = "SB ipc sender", Priority = ThreadPriority.AboveNormal };
        _senderThread.Start();
        CheckSystemState();
    }

    /// <summary>Asks a connected window to come to the front. Returns false if no window is connected.</summary>
    public bool ActivateClient() => SendEvent(w => w.Begin(MessageType.Activate));

    /// <summary>Unplugs every virtual controller, then undoes whatever the journal still holds.</summary>
    public (int Reverted, int Failed) PanicRestore()
    {
        var result = _journal.StopAndRevertAll(() =>
        {
            _profiles.SuspendEmulation();
            _emulation.StopAll();
        }, "panic restore");
        _hiddenByOthersAnswered = false; // Panic restore asks again about controllers hidden by others
        CheckSystemState();
        return result;
    }

    /// <summary>
    /// This Windows session left the screen (another user switched in, or a remote session ended): undo every change and
    /// let the controllers go, so the other user gets the PC as it normally is.
    /// </summary>
    public void DetachFromSession()
    {
        if (_detached) return;
        _detached = true;
        // Each step on its own: one that fails must not keep the rollback after it from running. The controllers go
        // first, so their emulation goes with them, and returns by the profile when they come back.
        Step(_manager.Pause);
        Step(_emulation.StopAll);
        Step(() =>
        {
            _microphone.Release();
            _mic.SettingsChanged(); // the mute light follows
            SendEvent(w => w.Begin(MessageType.Microphone).Bool(false));
        });
        Step(() =>
        {
            var (reverted, failed) = _journal.RevertAll("another Windows user has the screen");
            Log.Information("Another Windows user has the screen: controllers let go ({Reverted} change(s) undone, {Failed} left)", reverted, failed);
        });

        static void Step(Action step)
        {
            try
            {
                step();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Letting go for another Windows user: a step failed");
            }
        }
    }

    /// <summary>This session has the screen again: find the controllers, which come back with their profile's emulation.</summary>
    public void AttachToSession()
    {
        if (!_detached) return;
        _detached = false;
        _manager.Resume();
        Log.Information("This Windows session has the screen again");
    }

    // ── Notices that wait for the user (attention) ──────────────────────────
    // Codes: "journal-recovered" (text: kinds; answer: undo them or keep things as they are), "hidhide-foreign" (text:
    // count; answer: show those controllers to games), "hidhide-busy" (no answer: closes itself once HidHide is free).

    /// <summary>What the journal and HidHide need from the user, after a start or a Panic restore.</summary>
    private void CheckSystemState()
    {
        var recovered = _journal.RecoveredEntries;
        if (recovered.Count > 0)
            SetAttention("journal-recovered", NoticeKind.Error, string.Join(",", recovered.Select(e => e.Kind).Distinct()), null);
        else ClearAttention("journal-recovered");

        // The demo changes nothing in the system, so it does not look at HidHide either.
        _hiddenByOthers = _hiddenByOthersAnswered || DemoFile is not null ? [] : _hidHide.HiddenByOthers();
        if (_hiddenByOthers.Count > 0)
            SetAttention("hidhide-foreign", NoticeKind.Error, _hiddenByOthers.Count.ToString(System.Globalization.CultureInfo.InvariantCulture), null);
        else ClearAttention("hidhide-foreign");

        if (DemoFile is null && (_hidHide.HasPending || (_hidHide.State == HidHideState.Busy && _journal.HasOrphansOf(HidHideService.Kind))))
            OnHidHideBlocked();
    }

    /// <summary>A change was recorded: make sure a guard undoes it if this process dies. Checked again shortly after,
    /// in case a guard that had nothing to watch was just leaving.</summary>
    private void OnRecorded() => ThreadPool.QueueUserWorkItem(_ =>
    {
        try
        {
            Guard.Ensure();
            Thread.Sleep(3000);
            Guard.Ensure();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "The guard could not be started");
        }
    });

    private void SetAttention(string code, NoticeKind kind, string? text, string? path)
    {
        lock (_attentionLock) _attention[code] = (kind, text, path);
        SendNotice(kind, code, text, path);
    }

    private void ClearAttention(string code)
    {
        bool had;
        lock (_attentionLock) had = _attention.Remove(code);
        if (had) SendNotice(NoticeKind.Info, "resolved", code, null);
    }

    /// <summary>HidHide was busy while SenseBridge tried to show a controller again: say so, and retry every 2 s.</summary>
    private void OnHidHideBlocked()
    {
        SetAttention("hidhide-busy", NoticeKind.Error, null, null);
        lock (_attentionLock) _hidHideRetry ??= new System.Threading.Timer(_ => RetryHidHide(), null, 2000, 2000);
    }

    private void RetryHidHide()
    {
        try
        {
            if (_hidHide.State != HidHideState.Ready) return;
            _hidHide.RetryPending();
            _journal.RevertAll("HidHide is free again", includeOwn: false);
            if (_hidHide.HasPending || _journal.HasOrphansOf(HidHideService.Kind)) return;
            lock (_attentionLock)
            {
                _hidHideRetry?.Dispose();
                _hidHideRetry = null;
            }
            ClearAttention("hidhide-busy");
            CheckSystemState();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Retrying HidHide failed");
        }
    }

    private void Answer(string? code, bool yes)
    {
        switch (code)
        {
            case "journal-recovered":
                if (yes) _journal.RevertRecovered();
                else _journal.DiscardRecovered();
                break;
            case "hidhide-foreign":
                if (yes) _hidHide.ShowToGames(_hiddenByOthers);
                _hiddenByOthersAnswered = true;
                break;
        }
        CheckSystemState();
    }

    // ── Pipe server ────────────────────────────────────────────────────────

    private void ServeLoop()
    {
        var payload = new byte[IpcProtocol.MaxFrame];
        var nameTakenTold = false;
        while (!_cts.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = new NamedPipeServerStream(IpcProtocol.PipeName, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
                pipe.WaitForConnection();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                pipe?.Dispose();
                // Another program holds SenseBridge's pipe name: say so once, keep the host running, try again.
                if (ex is UnauthorizedAccessException && !nameTakenTold)
                {
                    nameTakenTold = true;
                    Log.Error(ex, "Another program holds SenseBridge's pipe name; the window cannot connect until it lets go");
                    Volatile.Write(ref _pipeNameTakenUntold, 1);
                    PipeNameTaken?.Invoke();
                }
                else if (ex is IOException)
                {
                    Log.Warning(ex, "Pipe server could not start; retrying");
                }
                Thread.Sleep(ex is UnauthorizedAccessException ? 5000 : 1000);
                continue;
            }

            // Only SenseBridge's own window and command line may drive the host.
            if (!IsOurClient(pipe))
            {
                pipe.Dispose();
                continue;
            }
            try
            {
                Serve(pipe, payload);
            }
            catch (Exception ex)
            {
                // Whatever a client sends, only its connection ends.
                Log.Error(ex, "The connection to the window failed");
                SetClient(null);
            }
            finally
            {
                pipe.Dispose();
            }

            Log.Information("UI disconnected");
            // The demo lives as long as its window.
            if (DemoFile is not null)
            {
                RequestQuit();
                return;
            }
            if (_probe is not null) SetProbe(false);
        }
    }

    private void Serve(NamedPipeServerStream pipe, byte[] payload)
    {
        using var conn = new IpcConnection(pipe);
        Log.Information("UI connected");
        lock (_sentVersions)
        {
            _sentVersions.Clear();
            _sentOutputVersions.Clear();
        }
        // Hello first, before the sender sees the client: the window reads nothing else as a greeting.
        conn.Send(_welcomeWriter.Begin(MessageType.Hello).I32(IpcProtocol.Version).I32(IpcProtocol.StateSize)
            .I32(IpcProtocol.OutputSize).Bool(DemoFile is not null).Bool(Crashed).I32(RolledBack)
            .Str(AppInfo.Version).Frame);
        SetClient(conn);
        try
        {
            SendWelcome();
            while (conn.Receive(payload, out var type, out var length))
            {
                try
                {
                    Handle(type, payload.AsSpan(0, length));
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Command {Type} failed", type);
                }
            }
        }
        finally
        {
            SetClient(null);
        }
    }

    private void SetClient(IpcConnection? conn)
    {
        _client = conn;
        _windowShown.Set(); // a new window shows; one that left leaves nothing to wait for
        if (conn is null) _clientReady.Reset();
        else _clientReady.Set();
    }

    private int _refusedClients;

    /// <summary>
    /// The process at the other end is SenseBridge's window, its command line or the host's own Panic restore shortcut
    /// (SenseBridge.Host.exe --panic-restore), and not a sandboxed program: a Low integrity process may open the pipe
    /// for reading. Anything that cannot be read refuses it (<see cref="PipePeer"/>); never throws.
    /// </summary>
    private bool IsOurClient(NamedPipeServerStream pipe)
    {
        var pid = PipeOwner.ClientProcessId(pipe.SafePipeHandle);
        if (PipePeer.IsTrusted(pid, out var path, "SenseBridge.App", "sensebridge", "SenseBridge.Host")) return true;
        // The first refusal is worth a warning; a program that keeps trying must not fill the log.
        Log.Write(_refusedClients++ == 0 ? Serilog.Events.LogEventLevel.Warning : Serilog.Events.LogEventLevel.Debug,
            "Pipe client {Name} ({Pid}) is not SenseBridge or is sandboxed; refused", path is null ? "?" : Path.GetFileName(path), pid);
        return false;
    }

    private int _pipeNameTakenUntold;

    /// <summary>Another program holds the pipe name: the tray says so once (<see cref="ClaimPipeNameTaken"/>).</summary>
    public event Action? PipeNameTaken;

    /// <summary>
    /// True once after the pipe name was found taken: the caller shows it. The tray asks both on the event and right after
    /// it subscribed, since the host may find it taken before the tray listens.
    /// </summary>
    public bool ClaimPipeNameTaken() => Interlocked.Exchange(ref _pipeNameTakenUntold, 0) == 1;

    private void SendWelcome()
    {
        foreach (var s in _manager.Sessions)
        {
            SendDevice(s);
            SendEvent(w => w.Begin(MessageType.Haptics).I32(s.Id).Str(_haptics.StatusOf(s.Id)));
            if (_emulation.ModeOf(s.Id) is var mode and not EmulationMode.Off)
                SendEvent(w => w.Begin(MessageType.Emulation).I32(s.Id).U8((byte)mode).Bool(_emulation.HiddenOf(s.Id)).Str(null));
            else
            {
                string? failed;
                lock (_failedEmulation) _failedEmulation.TryGetValue(s.Id, out failed);
                if (failed is not null) SendEvent(w => w.Begin(MessageType.Emulation).I32(s.Id).U8((byte)EmulationMode.Off).Bool(false).Str(failed));
            }
        }
        SendBluetooth();
        SendEvent(w => w.Begin(MessageType.Microphone).Bool(_mic.Muted));
        var (baseId, active, game) = _profiles.Current;
        SendEvent(w => w.Begin(MessageType.Profile).Str(baseId).Str(active).Str(game));
        List<KeyValuePair<string, (NoticeKind Kind, string? Text, string? Path)>> waiting;
        lock (_attentionLock) waiting = [.. _attention];
        foreach (var (code, (kind, text, path)) in waiting) SendNotice(kind, code, text, path);
    }

    private void Handle(MessageType type, ReadOnlySpan<byte> payload)
    {
        var r = new FrameReader(payload);
        switch (type)
        {
            case MessageType.SetOutput:
                {
                    var id = r.I32();
                    var output = r.Struct<OutputState>();
                    var s = Find(id);
                    if (s is not null) _lighting.SetRequested(s, output);
                    break;
                }
            case MessageType.StartRecording:
                {
                    var s = Find(r.I32());
                    if (s is not null && _recorder is null) _recorder = new SessionRecorder(s);
                    break;
                }
            case MessageType.StopRecording:
                StopRecording();
                break;
            case MessageType.SaveDiagnostics:
                {
                    var path = r.Str();
                    var extra = r.Str();
                    // The window picks the file; the host writes only a .zip on this PC, never a share or a device.
                    if (!LocalFile.Is(path, ".zip") || !Directory.Exists(Path.GetDirectoryName(path)))
                    {
                        Log.Warning("Diagnostics not saved: {Path} is not a .zip in a folder on this PC", path);
                        SendNotice(NoticeKind.Error, "diagnostics", null, null);
                        break;
                    }
                    try
                    {
                        DiagnosticsBundle.Create(path!, new DiagnosticsInput(_manager.Sessions, _settings.FilePath, extra + "\n" + PerfText(), "host"));
                        SendNotice(NoticeKind.Saved, "diagnostics", null, path);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        Log.Warning(ex, "Diagnostics could not be saved");
                        SendNotice(NoticeKind.Error, "diagnostics", null, null);
                    }
                    break;
                }
            case MessageType.RefreshBluetooth:
                SendBluetooth();
                break;
            case MessageType.PanicRestore:
                {
                    var (reverted, failed) = PanicRestore();
                    SendNotice(failed == 0 ? NoticeKind.Info : NoticeKind.Error, "panic-restore", $"{reverted}/{failed}", null);
                    break;
                }
            case MessageType.SetPerfProbe:
                SetProbe(r.Bool());
                break;
            case MessageType.NoticeAnswer:
                Answer(r.Str(), r.Bool());
                break;
            case MessageType.ShowTrayHint:
                TrayHintRequested?.Invoke();
                break;
            case MessageType.WindowShown:
                if (r.Bool()) _windowShown.Set();
                else _windowShown.Reset();
                break;
            case MessageType.ReloadSettings:
                _settings.Load();
                AppLog.Masker.Enabled = _settings.Current.Privacy.MaskPersonalData;
                HostText.SetLanguage(_settings.Current.Language);
                _profiles.SettingsChanged();
                _lighting.SetSound(_settings.Current.Sound);
                _haptics.SetSound(_settings.Current.Sound);
                _mic.SettingsChanged();
                SettingsReloaded?.Invoke();
                break;
            case MessageType.SetProfile:
                _profiles.Choose(r.Str() ?? Profile.DefaultId);
                break;
            case MessageType.ReloadProfiles:
                // Emulation can wait on the driver for seconds: the profile worker does it, not the pipe thread.
                _profiles.Reload(r.Bool());
                break;
            case MessageType.UiClick:
                {
                    var s = Find(r.I32());
                    if (s is not null) _lighting.Click(s);
                    break;
                }
            case MessageType.TestHaptics:
                _haptics.Test(r.I32());
                break;
            case MessageType.PlayHapticsFile:
                {
                    var id = r.I32();
                    var path = r.Str();
                    // Reading a file can take a moment: not on the pipe thread.
                    if (path is not null) ThreadPool.QueueUserWorkItem(_ => _haptics.PlayFile(id, path));
                    break;
                }
            case MessageType.SetLighting:
                _lighting.SetParameters(r.Struct<LightingParams>());
                break;
            case MessageType.Quit:
                RequestQuit();
                break;
        }
    }

    private ControllerSession? Find(int id)
    {
        foreach (var s in _manager.Sessions)
            if (s.Id == id) return s;
        return null;
    }

    // ── Streaming (allocation-free) ────────────────────────────────────────

    private void SendLoop()
    {
        var w = new FrameWriter();
        using var timer = new HighResolutionTimer();
        var start = Stopwatch.GetTimestamp();
        // After sleep or a pause, carry on from now: catching up would send thousands of frames in a burst.
        var pacer = new FixedRatePacer(SendPeriodMs);
        long tick = 0;
        while (!_cts.IsCancellationRequested)
        {
            tick++;
            var now = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            var due = pacer.Next(now) - now;
            if (due > 0) timer.Wait(due);

            var conn = _client;
            if (conn is null)
            {
                // No window: nothing to send until one connects.
                WaitHandle.WaitAny([_clientReady.WaitHandle, _cts.Token.WaitHandle]);
                continue;
            }
            if (!_windowShown.IsSet)
            {
                // Minimised: nothing is drawn. The versions below send the newest state once it shows again.
                WaitHandle.WaitAny([_windowShown.WaitHandle, _cts.Token.WaitHandle]);
                continue;
            }

            var sessions = _manager.Sessions; // small array copy at 60 Hz; see note in ARCHITECTURE.md
            foreach (var s in sessions)
            {
                var version = s.StateVersion;
                bool changed;
                lock (_sentVersions)
                {
                    changed = !_sentVersions.TryGetValue(s.Id, out var sent) || sent != version;
                    if (changed) _sentVersions[s.Id] = version;
                }
                if (changed)
                {
                    var st = s.GetState();
                    conn.Send(w.Begin(MessageType.State).I32(s.Id).I64(Stopwatch.GetTimestamp()).Struct(ref st).Frame);
                }

                // What the controller really shows (lighting scenes animate here), so the window draws the same.
                var outputVersion = s.OutputVersion;
                lock (_sentVersions)
                {
                    changed = !_sentOutputVersions.TryGetValue(s.Id, out var sent) || sent != outputVersion;
                    if (changed) _sentOutputVersions[s.Id] = outputVersion;
                }
                if (changed)
                {
                    var o = s.GetOutput();
                    conn.Send(w.Begin(MessageType.Output).I32(s.Id).Struct(ref o).Frame);
                }
                if (tick % StatsEveryTicks == 0)
                {
                    SendStats(conn, w, s);
                    if (_haptics.TakeStats(s.Id) is { } h)
                    {
                        w.Begin(MessageType.HapticsLevels).I32(s.Id).F64(h.PeakLeft).F64(h.PeakRight).F64(h.LatencyMs)
                            .I64(h.Underruns).Bool(h.Sounding);
                        _haptics.TakeSpectrum(s.Id, _spectrum);
                        foreach (var band in _spectrum) w.F64(band);
                        conn.Send(w.Frame);
                    }
                }
            }

            if (tick % StatsEveryTicks == 0 && _recorder is { } rec)
                conn.Send(w.Begin(MessageType.Recording).Bool(true).Str(null).I64(rec.ReportsWritten).Frame);
            if (tick % PerfEveryTicks == 0 && _probe is not null) SendPerf(conn, w);
        }
    }

    private void SendStats(IpcConnection conn, FrameWriter w, ControllerSession s)
    {
        var rate = s.InputRate.Snapshot();
        var lat = s.ProcessingLatency.Snapshot();
        w.Begin(MessageType.Stats).I32(s.Id)
            .F64(rate.Hz).F64(rate.AvgIntervalMs).F64(rate.MinIntervalMs).F64(rate.MaxIntervalMs).I64(rate.Total).I64(rate.Lost)
            .I64(s.OutputRate.Snapshot().Total)
            .I64(lat.Count).F64(lat.P50Ms).F64(lat.P99Ms).F64(lat.MaxMs)
            .I64(s.ReaderAllocatedBytes);
        var n = s.Reports.CopyLatest(ReportDirection.In, _hex);
        w.Bytes(_hex.AsSpan(0, n));
        n = s.Reports.CopyLatest(ReportDirection.Out, _hex);
        w.Bytes(_hex.AsSpan(0, n));
        conn.Send(w.Frame);
    }

    private void SendPerf(IpcConnection conn, FrameWriter w)
    {
        var p = _metrics.Sample();
        var probe = _probe;
        var t = probe?.Lateness.Snapshot() ?? default;
        conn.Send(w.Begin(MessageType.HostPerf).F64(p.CpuPercent).F64(p.WorkingSetMb).I32(p.Gen0).I32(p.Gen1).I32(p.Gen2)
            .F64(p.TotalGcPauseMs).F64(p.AllocatedMbPerSecond).Bool(probe is not null).I64(probe?.Ticks ?? 0)
            .F64(t.P50Ms).F64(t.P99Ms).F64(t.MaxMs).Frame);
    }

    private string PerfText()
    {
        var p = _metrics.Sample();
        var text = "Host: " + ProcessMetrics.Format(p);
        if (_probe is not null)
        {
            var t = _probe.Lateness.Snapshot();
            text += System.FormattableString.Invariant($"\nHost RT probe 10.67 ms: p50 {t.P50Ms:0.000} p99 {t.P99Ms:0.000} max {t.MaxMs:0.000} ms over {_probe.Ticks} ticks");
        }
        return text;
    }

    // ── Events ─────────────────────────────────────────────────────────────

    /// <summary>Emulation did not start while no window was open (the tray may say so).</summary>
    public event Action? EmulationFailed;

    /// <summary>The settings as last read: the tray checks which notifications are on.</summary>
    public AppSettings CurrentSettings => _settings.Current;

    // ── The tray menu's choices (the same paths the window's requests take) ──

    public IReadOnlyList<(string Id, string Name)> ProfileNames => _profiles.Names;

    public (string Base, string Active, string? Game) CurrentProfile => _profiles.Current;

    public void ChooseProfile(string id) => _profiles.Choose(id);

    public EmulationMode EmulationOf(ControllerSession session) => _emulation.ModeOf(session.Id);

    public void SetEmulation(EmulationMode mode) => _profiles.SetEmulation(mode);

    public bool MicMuted => _mic.Muted;

    /// <summary>The microphone follows the Mute button (a setting): only then can the tray mute it.</summary>
    public bool MicControlOn => _settings.Current.Sound.MuteButtonMutesMic;

    public void ToggleMic() => _mic.Pressed();

    /// <summary>A controller came or went (the tray updates its icon).</summary>
    public event Action? ControllersChanged;

    private void OnConnected(ControllerSession s)
    {
        // Real-time sessions: no blocking gen2 collections while a controller is connected (SPEC §7.2).
        GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
        _lighting.Attach(s);
        _haptics.Attach(s);
        _profiles.Attach(s);
        SendDevice(s);
        ControllersChanged?.Invoke();
    }

    private void OnDisconnected(ControllerSession s, string reason)
    {
        if (_recorder is not null) StopRecording();
        _emulation.Remove(s);
        _profiles.Detach(s);
        _haptics.Detach(s);
        _lighting.Detach(s);
        lock (_sentVersions)
        {
            _sentVersions.Remove(s.Id);
            _sentOutputVersions.Remove(s.Id);
        }
        SendEvent(w => w.Begin(MessageType.DeviceRemoved).I32(s.Id).Str(reason));
        if (_manager.Sessions.Count == 0) GCSettings.LatencyMode = GCLatencyMode.Interactive;
        ControllersChanged?.Invoke();
    }

    private void SendDevice(ControllerSession s)
    {
        var info = s.Info;
        SendEvent(w => w.Begin(MessageType.DeviceAdded).I32(s.Id).U8((byte)s.Kind).U8((byte)s.Transport).Bool(s.IsSimulated)
            .Str(info.MacAddress).Str(info.FirmwareVersion).Str(info.HardwareVersion).Bool(info.CalibrationOk));
        var output = s.GetOutput();
        SendEvent(w => w.Begin(MessageType.Output).I32(s.Id).Struct(ref output));
    }

    private void SendBluetooth()
    {
        BluetoothReport r;
        try
        {
            r = BluetoothCheck.Run();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Bluetooth check failed");
            return;
        }
        SendEvent(w =>
        {
            w.Begin(MessageType.Bluetooth).U8((byte)r.Verdict).I32(r.Radios.Count);
            foreach (var radio in r.Radios) w.Str(radio.Name).Str(radio.Manufacturer).Str(radio.VersionText);
            w.I32(r.GamingAdapters.Count);
            foreach (var g in r.GamingAdapters) w.Str(g.Vendor).Str(g.Product);
            w.I32(r.ControllersOnBluetooth);
            return w;
        });
    }

    private void StopRecording()
    {
        var rec = Interlocked.Exchange(ref _recorder, null);
        if (rec is null) return;
        var path = rec.FilePath;
        var count = rec.ReportsWritten;
        rec.Dispose();
        SendEvent(w => w.Begin(MessageType.Recording).Bool(false).Str(path).I64(count));
        SendNotice(NoticeKind.Saved, "session", count.ToString(System.Globalization.CultureInfo.InvariantCulture), path);
    }

    private void SetProbe(bool on)
    {
        if (on && _probe is null)
        {
            _probe = new RealtimeTicker(64 * 1000.0 / 6000); // haptics cadence, PROTOCOL.md §8
            _probe.Start();
        }
        else if (!on && _probe is not null)
        {
            _probe.Dispose();
            _probe = null;
        }
    }

    private void SendNotice(NoticeKind kind, string title, string? text, string? path) =>
        SendEvent(w => w.Begin(MessageType.Notice).U8((byte)kind).Str(title).Str(text).Str(path));

    private bool SendEvent(Func<FrameWriter, FrameWriter> build)
    {
        var conn = _client;
        if (conn is null) return false;
        lock (_eventLock) return conn.Send(build(_eventWriter).Frame);
    }

    public void Dispose()
    {
        // Each step on its own: one that fails must not keep the others (and the journal after them) from running.
        Step(() => SendEvent(w => w.Begin(MessageType.HostExiting)));
        _cts.Cancel();
        Step(() =>
        {
            lock (_attentionLock) _hidHideRetry?.Dispose();
        });
        Step(StopRecording);
        Step(() => _probe?.Dispose());
        Step(() => _client?.Dispose());
        Step(_profiles.Dispose); // keys and mouse buttons let go
        Step(_emulation.Dispose); // virtual controllers out, real ones visible again
        Step(_haptics.Dispose); // sound devices closed, motor fields back
        Step(_mic.Dispose); // the microphone unmuted
        Step(_lighting.Dispose); // stop animating before the sessions close
        Step(_manager.Dispose); // sessions send a neutral report (no rumble, triggers off)

        static void Step(Action step)
        {
            try
            {
                step();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Shutdown step failed");
            }
        }
    }
}

/// <summary>No keyboard or mouse output (not Windows).</summary>
internal sealed class NoInput : IInputInjector
{
    public void Key(in KeyStroke key, bool down) { }
    public void MouseButton(MouseAction button, bool down) { }
    public void Wheel(int notches) { }
    public void Move(int dx, int dy) { }
}
