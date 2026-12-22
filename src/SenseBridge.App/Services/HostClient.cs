using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using SenseBridge.App.Localization;
using SenseBridge.Devices;
using SenseBridge.Diagnostics;
using SenseBridge.Ipc;
using SenseBridge.Lighting;
using SenseBridge.Protocol;
using SenseBridge.Threading;
using SenseBridge.Virtual;
using Serilog;

namespace SenseBridge.App.Services;

/// <summary>A controller that lives in SenseBridge.Host, mirrored from pipe messages.</summary>
public sealed class RemoteController(int id, ControllerKind kind, Transport transport, bool simulated, ControllerInfo info)
    : IControllerView
{
    private readonly StateSnapshot<ControllerState> _state = new();
    private readonly StateSnapshot<OutputState> _output = new(OutputState.Default);

    public int Id { get; } = id;
    public ControllerKind Kind { get; } = kind;
    public Transport Transport { get; } = transport;
    public bool IsSimulated { get; } = simulated;
    public ControllerInfo Info { get; } = info;
    public int StateVersion => _state.Version;
    public int OutputVersion => _output.Version;
    public ControllerStats Stats { get; internal set; } = ControllerStats.Empty;

    /// <summary>How games see this controller (Phase 4).</summary>
    public EmulationMode Emulation { get; internal set; }

    /// <summary>The real controller is hidden from games while a virtual one stands in.</summary>
    public bool Hidden { get; internal set; }

    /// <summary>Haptics from sound: null while sound plays, otherwise why not (a code from the host's HapticsService).</summary>
    public string? HapticsStatus { get; internal set; } = "off";

    /// <summary>The latest levels and latency while haptics are open, whether sound drives the actuators, and when they came (Environment.TickCount64).</summary>
    public (double Left, double Right, double LatencyMs, long Underruns, bool Sounding, long At) HapticsLevels { get; internal set; }

    /// <summary>The actuators' spectrum with the latest levels: 8 bands, 0–1 (written on the pipe thread).</summary>
    public double[] HapticsSpectrum { get; } = new double[8];

    public ControllerState GetState() => _state.Read();

    public OutputState GetOutput() => _output.Read();

    internal void PublishState(in ControllerState s) => _state.Write(s);

    internal void PublishOutput(in OutputState o) => _output.Write(o);
}

public readonly record struct HostPerfSample(
    ProcessSample Process, bool ProbeOn, long ProbeTicks, LatencyStats ProbeLateness);

public sealed record BluetoothSummary(BluetoothVerdict Verdict, IReadOnlyList<(string Name, string Manufacturer, string Version)> Radios,
    IReadOnlyList<(string Vendor, string? Product)> GamingAdapters, int ControllersOnBluetooth);

/// <summary>
/// The window's connection to SenseBridge.Host (ARCHITECTURE.md "Two processes"). Starts the host if needed,
/// mirrors devices and state, and sends commands. Events fire on the reader thread — marshal to the UI.
/// </summary>
public sealed class HostClient : IDisposable
{
    private readonly Dictionary<int, RemoteController> _devices = [];
    private readonly Lock _lock = new();
    private readonly FrameWriter _writer = new();
    private readonly Lock _writeLock = new();
    private IpcConnection? _conn;
    private Thread? _reader;
    private string[] _hostArgs = [];
    private volatile bool _exitAnnounced;
    private readonly Lock _earlyLock = new();
    private List<Action>? _early = [];

    public event Action<RemoteController>? DeviceAdded;
    public event Action<RemoteController, string?>? DeviceRemoved;
    public event Action<NoticeKind, string?, string?, string?>? Notice;
    public event Action<BluetoothSummary>? Bluetooth;
    public event Action<bool, string?, long>? Recording;
    public event Action<HostPerfSample>? HostPerf;

    /// <summary>A controller's emulation changed; the string is an error code or null (see the host's EmulationService).</summary>
    public event Action<RemoteController, string?>? EmulationChanged;

    /// <summary>A controller's haptics status changed (on the pipe thread).</summary>
    public event Action<RemoteController>? HapticsChanged;

    /// <summary>The Mute button has the PC's microphone muted (the latest Microphone event).</summary>
    public bool MicMuted { get; private set; }

    /// <summary>The microphone was muted or unmuted (on the pipe thread).</summary>
    public event Action? MicrophoneChanged;
    public event Action? ActivateRequested;
    public event Action? Disconnected;

    public bool IsDemo { get; private set; }
    public bool HostCrashed { get; private set; }
    public int RolledBack { get; private set; }

    /// <summary>The profile the user chose, the one running now, and the game that made it run (the latest Profile event).</summary>
    public (string Base, string Active, string? Game) Profile { get; private set; } = ("default", "default", null);

    /// <summary>The host switched profiles (on the pipe thread).</summary>
    public event Action? ProfileChanged;
    public string? HostVersion { get; private set; }

    /// <summary>Delay between the host reading a state and the window receiving it (same-machine QPC clock).</summary>
    public LatencyHistogram PipeLatency { get; } = new();

    public IReadOnlyList<RemoteController> Devices
    {
        get
        {
            lock (_lock) return [.. _devices.Values];
        }
    }

    /// <summary>
    /// The host went away without saying so (a crash, "End task"); its guard or the next host undoes its changes. Raised on
    /// the reader thread. A host that exits normally raises <see cref="Disconnected"/> instead.
    /// </summary>
    public event Action? HostLost;

    /// <summary>
    /// The window's view models listen now: notices and emulation errors that came while it was being built (the host
    /// sends waiting messages right after its greeting) are raised in order, later ones at once.
    /// </summary>
    public void Listening()
    {
        List<Action> held;
        lock (_earlyLock)
        {
            held = _early ?? [];
            _early = null;
        }
        foreach (var raise in held) raise();
    }

    private void Raise(Action raise)
    {
        lock (_earlyLock)
        {
            if (_early is not null)
            {
                _early.Add(raise);
                return;
            }
        }
        raise();
    }

    /// <summary>
    /// After <see cref="HostLost"/>: forgets the old host's controllers and connects again, starting a new host (which
    /// first waits for the old one's changes to be undone). Throws like <see cref="ConnectOrLaunch"/>.
    /// </summary>
    public void Reconnect()
    {
        var old = _conn;
        _conn = null;
        old?.Dispose();
        List<RemoteController> gone;
        lock (_lock)
        {
            gone = [.. _devices.Values];
            _devices.Clear();
        }
        foreach (var d in gone) DeviceRemoved?.Invoke(d, "host-restart");
        _exitAnnounced = false;
        ConnectOrLaunch(_hostArgs);
    }

    /// <summary>Connects to a running host or starts one next to this exe. Throws if it cannot.</summary>
    public void ConnectOrLaunch(string[] hostArgs)
    {
        _hostArgs = hostArgs;
        var payload = new byte[IpcProtocol.MaxFrame];
        var pipe = TryConnect(300);
        // Another version, or a copy from another folder: it quits (undoing its changes) and ours starts instead.
        if (pipe is not null && !Greet(pipe, payload, mayReplace: true)) pipe = null;
        if (pipe is null)
        {
            var dir = AppContext.BaseDirectory;
            var exe = Path.Combine(dir, "SenseBridge.Host.exe");
            foreach (var required in new[] { exe, Path.Combine(dir, "SenseBridge.Host.dll"), Path.Combine(dir, "SenseBridge.Host.runtimeconfig.json") })
            {
                if (!File.Exists(required))
                    throw new FileNotFoundException($"{Path.GetFileName(required)} is missing next to the app. Rebuild or reinstall SenseBridge.", required);
            }

            Log.Information("Starting host");
            var start = new ProcessStartInfo(exe, string.Join(' ', hostArgs)) { UseShellExecute = false, RedirectStandardError = true };
            using var host = Process.Start(start) ?? throw new InvalidOperationException("SenseBridge.Host could not be started.");
            var errors = new System.Text.StringBuilder();
            host.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is not null) lock (errors) errors.AppendLine(e.Data);
            };
            host.BeginErrorReadLine();

            var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 10;
            while (pipe is null && Stopwatch.GetTimestamp() < deadline)
            {
                pipe = TryConnect(300);
                // Exit code 0 = another host already owns the pipe (keep trying to reach it); anything else = it failed.
                if (pipe is null && host.HasExited && host.ExitCode != 0)
                {
                    host.WaitForExit(); // flush the stderr reader
                    string reason;
                    lock (errors) reason = errors.ToString().Trim();
                    Log.Error("Host exited with code {Code}: {Reason}", host.ExitCode, reason);
                    throw new InvalidOperationException(
                        $"SenseBridge.Host stopped right away (exit code {host.ExitCode})." + (reason.Length > 0 ? $"\n\n{reason}" : ""));
                }
            }
            if (pipe is null) throw new TimeoutException("SenseBridge.Host did not answer within 10 seconds.");
            Greet(pipe, payload, mayReplace: false);
        }

        _reader = new Thread(() => ReadLoop(payload)) { IsBackground = true, Name = "SB host client" };
        _reader.Start();
    }

    /// <summary>
    /// Reads the host's greeting and decides (<see cref="HostCheck"/>). True when this window works with it; false when it
    /// was another version or another folder's copy and has quit. Throws when it does not greet, or does not leave.
    /// </summary>
    private bool Greet(NamedPipeClientStream pipe, byte[] payload, bool mayReplace)
    {
        var conn = new IpcConnection(pipe);
        if (!conn.Receive(payload, out var type, out var length) || type != MessageType.Hello)
        {
            conn.Dispose();
            throw new IOException("SenseBridge.Host sent no greeting.");
        }
        var r = new FrameReader(payload.AsSpan(0, length));
        var protocol = r.I32();
        var sizesMatch = false;
        string? version = null;
        if (protocol == IpcProtocol.Version)
        {
            var stateSize = r.I32();
            var outputSize = r.I32();
            sizesMatch = stateSize == IpcProtocol.StateSize && outputSize == IpcProtocol.OutputSize;
            r.Bool();
            r.Bool();
            r.I32();
            version = r.Str();
        }
        var (hostName, hostDirectory, integrity) = HostProcess(pipe);
        if ((hostName is not null && !hostName.Equals("SenseBridge.Host", StringComparison.OrdinalIgnoreCase)) || integrity < Elevation.MediumIntegrity)
        {
            // Someone else answers at SenseBridge's address: talk to nobody, ask nobody to quit.
            conn.Dispose();
            Log.Error("Pipe server {Name} (integrity {Integrity}) is not SenseBridge.Host; refused", hostName, integrity);
            throw new IOException(Loc.T("App.PipeImpostor"));
        }
        if (HostCheck.Decide(protocol, sizesMatch, version, hostDirectory, AppInfo.Version, AppContext.BaseDirectory) == HostCheck.Verdict.Use)
        {
            _conn = conn;
            HandleHello(payload.AsSpan(0, length));
            return true;
        }
        if (!mayReplace)
        {
            conn.Dispose();
            throw new InvalidDataException("SenseBridge.Host is a different version than this window. Reinstall SenseBridge.");
        }

        Log.Warning("SenseBridge.Host {Version} from {Folder} is running; asking it to quit", version ?? $"protocol {protocol}",
            hostDirectory is null ? "?" : SenseBridge.Logging.AppLog.Masker.Mask(hostDirectory));
        // Keep reading what it sends: the pipe has no buffer, so a host whose writes nobody reads would never get to
        // read the Quit (both sides stuck writing).
        var drain = new Thread(() =>
        {
            var discard = new byte[IpcProtocol.MaxFrame];
            while (conn.Receive(discard, out _, out _))
            {
            }
        })
        { IsBackground = true, Name = "SB old host drain" };
        drain.Start();
        conn.Send(new FrameWriter().Begin(MessageType.Quit).Frame);
        // It undoes its changes on the way out; every version holds the same mutex until it is gone.
        var deadline = Environment.TickCount64 + 20_000;
        while (AppPaths.IsHostRunning() && Environment.TickCount64 < deadline) Thread.Sleep(200);
        conn.Dispose();
        if (AppPaths.IsHostRunning()) throw new InvalidOperationException(Loc.T("App.OtherHostRunning"));
        Log.Information("The other SenseBridge.Host has quit");
        return false;
    }

    /// <summary>The image name, folder and integrity level of the process serving this pipe; nulls when they cannot be read.</summary>
    private static (string? Name, string? Directory, int? Integrity) HostProcess(NamedPipeClientStream pipe)
    {
        var pid = PipeOwner.ServerProcessId(pipe.SafePipeHandle);
        if (pid == 0) return (null, null, null);
        var integrity = Elevation.IntegrityOf(pid);
        try
        {
            using var process = Process.GetProcessById(pid);
            var name = process.ProcessName;
            try
            {
                return (name, process.MainModule?.FileName is { } exe ? Path.GetDirectoryName(exe) : null, integrity);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                return (name, null, integrity);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return (null, null, integrity);
        }
    }

    private static NamedPipeClientStream? TryConnect(int timeoutMs)
    {
        var pipe = new NamedPipeClientStream(".", IpcProtocol.PipeName, PipeDirection.InOut,
            PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous); // overlapped handle: a blocking read must not block writes
        try
        {
            pipe.Connect(timeoutMs);
            return pipe;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException)
        {
            pipe.Dispose();
            return null;
        }
    }

    private void HandleHello(ReadOnlySpan<byte> p)
    {
        var r = new FrameReader(p);
        var version = r.I32();
        var stateSize = r.I32();
        var outputSize = r.I32();
        if (version != IpcProtocol.Version || stateSize != IpcProtocol.StateSize || outputSize != IpcProtocol.OutputSize)
            throw new InvalidDataException("SenseBridge.Host is a different version than this window. Reinstall SenseBridge.");
        IsDemo = r.Bool();
        HostCrashed = r.Bool();
        RolledBack = r.I32();
        HostVersion = r.Str();
    }

    private void ReadLoop(byte[] payload)
    {
        var conn = _conn!;
        while (conn.Receive(payload, out var type, out var length))
        {
            try
            {
                Handle(type, payload.AsSpan(0, length));
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Host message {Type} failed", type);
            }
        }
        Log.Warning("Host connection closed");
        // A reconnect replaced this connection, or the host said goodbye: nothing was lost.
        if (!ReferenceEquals(conn, _conn) || _exitAnnounced) return;
        HostLost?.Invoke();
    }

    private void Handle(MessageType type, ReadOnlySpan<byte> p)
    {
        var r = new FrameReader(p);
        switch (type)
        {
            case MessageType.State:
                {
                    var d = Get(r.I32());
                    var sent = r.I64();
                    var st = r.Struct<ControllerState>();
                    PipeLatency.RecordTicks(Stopwatch.GetTimestamp() - sent);
                    d?.PublishState(st);
                    break;
                }
            case MessageType.Stats:
                {
                    var d = Get(r.I32());
                    var rate = new RateStats(r.F64(), r.F64(), r.F64(), r.F64(), r.I64(), r.I64());
                    var outputs = r.I64();
                    var lat = new LatencyStats(r.I64(), r.F64(), r.F64(), r.F64());
                    var alloc = r.I64();
                    var lastIn = r.Bytes().ToArray();
                    var lastOut = r.Bytes().ToArray();
                    if (d is not null) d.Stats = new ControllerStats(rate, outputs, lat, alloc, lastIn, lastOut);
                    break;
                }
            case MessageType.DeviceAdded:
                {
                    var id = r.I32();
                    var kind = (ControllerKind)r.U8();
                    var transport = (Transport)r.U8();
                    var sim = r.Bool();
                    var info = new ControllerInfo(kind, transport, r.Str(), r.Str(), r.Str(), r.Bool());
                    var d = new RemoteController(id, kind, transport, sim, info);
                    lock (_lock) _devices[id] = d;
                    DeviceAdded?.Invoke(d);
                    break;
                }
            case MessageType.Output:
                {
                    var d = Get(r.I32());
                    d?.PublishOutput(r.Struct<OutputState>());
                    break;
                }
            case MessageType.DeviceRemoved:
                {
                    var id = r.I32();
                    var reason = r.Str();
                    RemoteController? d;
                    lock (_lock)
                    {
                        _devices.Remove(id, out d);
                    }
                    if (d is not null) DeviceRemoved?.Invoke(d, reason);
                    break;
                }
            case MessageType.Notice:
                {
                    var (kind, title, text, path) = ((NoticeKind)r.U8(), r.Str(), r.Str(), r.Str());
                    Raise(() => Notice?.Invoke(kind, title, text, path));
                    break;
                }
            case MessageType.Bluetooth:
                {
                    var verdict = (BluetoothVerdict)r.U8();
                    var radios = new List<(string, string, string)>();
                    for (var i = r.I32(); i > 0; i--) radios.Add((r.Str()!, r.Str()!, r.Str()!));
                    var adapters = new List<(string, string?)>();
                    for (var i = r.I32(); i > 0; i--) adapters.Add((r.Str()!, r.Str()));
                    Bluetooth?.Invoke(new BluetoothSummary(verdict, radios, adapters, r.I32()));
                    break;
                }
            case MessageType.Recording:
                Recording?.Invoke(r.Bool(), r.Str(), r.I64());
                break;
            case MessageType.HostPerf:
                {
                    var sample = new ProcessSample(r.F64(), r.F64(), 0, 0, r.I32(), r.I32(), r.I32(), r.F64(), r.F64());
                    var on = r.Bool();
                    var ticks = r.I64();
                    var lat = new LatencyStats(ticks, r.F64(), r.F64(), r.F64());
                    HostPerf?.Invoke(new HostPerfSample(sample, on, ticks, lat));
                    break;
                }
            case MessageType.Profile:
                {
                    var b = r.Str() ?? "default";
                    var a = r.Str() ?? b;
                    Profile = (b, a, r.Str());
                    ProfileChanged?.Invoke();
                    break;
                }
            case MessageType.Emulation:
                {
                    var d = Get(r.I32());
                    var mode = (EmulationMode)r.U8();
                    var hidden = r.Bool();
                    var error = r.Str();
                    if (d is null) break;
                    d.Emulation = mode;
                    d.Hidden = hidden;
                    Raise(() => EmulationChanged?.Invoke(d, error));
                    break;
                }
            case MessageType.Haptics:
                {
                    var d = Get(r.I32());
                    var status = r.Str();
                    if (d is null) break;
                    d.HapticsStatus = status;
                    HapticsChanged?.Invoke(d);
                    break;
                }
            case MessageType.Microphone:
                MicMuted = r.Bool();
                MicrophoneChanged?.Invoke();
                break;
            case MessageType.HapticsLevels:
                {
                    var d = Get(r.I32());
                    var levels = (r.F64(), r.F64(), r.F64(), r.I64(), r.Bool(), Environment.TickCount64);
                    if (d is null) break;
                    for (var b = 0; b < d.HapticsSpectrum.Length; b++) d.HapticsSpectrum[b] = r.F64();
                    d.HapticsLevels = levels;
                    break;
                }
            case MessageType.Activate:
                ActivateRequested?.Invoke();
                break;
            case MessageType.HostExiting:
                _exitAnnounced = true;
                Disconnected?.Invoke();
                break;
        }
    }

    private RemoteController? Get(int id)
    {
        lock (_lock) return _devices.GetValueOrDefault(id);
    }

    // ── Commands ───────────────────────────────────────────────────────────

    public void SetOutput(IControllerView device, in OutputState output)
    {
        ArgumentNullException.ThrowIfNull(device);
        var o = output;
        Send(w => w.Begin(MessageType.SetOutput).I32(device.Id).Struct(ref o));
    }

    /// <summary>Lighting for all controllers; the host composes it over the requested output and echoes the result.</summary>
    public void SetLighting(in LightingParams parameters)
    {
        var p = parameters;
        Send(w => w.Begin(MessageType.SetLighting).Struct(ref p));
    }

    public void StartRecording(IControllerView device) => Send(w => w.Begin(MessageType.StartRecording).I32(device.Id));

    public void StopRecording() => Send(w => w.Begin(MessageType.StopRecording));

    public void SaveDiagnostics(string path, string? extra) => Send(w => w.Begin(MessageType.SaveDiagnostics).Str(path).Str(extra));

    public void RefreshBluetooth() => Send(w => w.Begin(MessageType.RefreshBluetooth));

    public void PanicRestore() => Send(w => w.Begin(MessageType.PanicRestore));

    /// <summary>A light haptic tick on the controller (the window's gamepad control, SPEC §8.10).</summary>
    public void UiClick(IControllerView device) => Send(w => w.Begin(MessageType.UiClick).I32(device.Id));

    /// <summary>A two-second sweep on the controller's actuators.</summary>
    public void TestHaptics(IControllerView device) => Send(w => w.Begin(MessageType.TestHaptics).I32(device.Id));

    /// <summary>A WAV file played on the controller's actuators (the host reads it).</summary>
    public void PlayHapticsFile(IControllerView device, string path) =>
        Send(w => w.Begin(MessageType.PlayHapticsFile).I32(device.Id).Str(path));

    /// <summary>Makes a profile the user's choice; the answer comes as ProfileChanged.</summary>
    public void SetProfile(string id) => Send(w => w.Begin(MessageType.SetProfile).Str(id));

    /// <summary>
    /// Profile files changed. <paramref name="retryEmulation"/> asks the host to start emulation again even if the mode
    /// is the same (after a failure or Panic restore); errors come as EmulationChanged.
    /// </summary>
    public void ReloadProfiles(bool retryEmulation = false) => Send(w => w.Begin(MessageType.ReloadProfiles).Bool(retryEmulation));

    public void SetPerfProbe(bool on) => Send(w => w.Begin(MessageType.SetPerfProbe).Bool(on));

    public void ReloadSettings() => Send(w => w.Begin(MessageType.ReloadSettings));

    /// <summary>Stops the host too (window closed while "close to tray" is off, or tray Exit).</summary>
    public void QuitHost() => Send(w => w.Begin(MessageType.Quit));

    /// <summary>Has the tray icon say that SenseBridge keeps running (the window closed to the tray for the first time).</summary>
    public void ShowTrayHint() => Send(w => w.Begin(MessageType.ShowTrayHint));

    /// <summary>The user answered a notice that waits for them (see <see cref="MessageType.NoticeAnswer"/>).</summary>
    public void AnswerNotice(string code, bool yes) => Send(w => w.Begin(MessageType.NoticeAnswer).Str(code).Bool(yes));

    private void Send(Func<FrameWriter, FrameWriter> build)
    {
        var conn = _conn;
        if (conn is null) return;
        lock (_writeLock) conn.Send(build(_writer).Frame);
    }

    public void Dispose() => _conn?.Dispose();
}
