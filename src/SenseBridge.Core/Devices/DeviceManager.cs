using SenseBridge.Hid;
using SenseBridge.Protocol;
using Serilog;

namespace SenseBridge.Devices;

/// <summary>
/// Keeps one <see cref="ControllerSession"/> per supported controller from all <see cref="IDeviceSource"/>s.
/// Hotplug: instant HID arrival notifications (<see cref="HidArrivalNotifier"/>). Polling every 5 s only stands in for
/// them (simulated sources, or notifications that could not start); with them it runs once a minute, and 5 s after a
/// controller could not be opened. Events fire on thread-pool threads.
/// </summary>
public sealed class DeviceManager : IDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan BackupPollInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan NotifyDebounce = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan RetryOpenAfter = TimeSpan.FromSeconds(5);

    private readonly IReadOnlyList<IDeviceSource> _sources;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, ControllerSession> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _failedPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Timer _pollTimer;
    private readonly Timer _debounceTimer;
    private readonly HidArrivalNotifier _notifier = new();
    private int _scanning;
    private bool _disposed;
    private bool _paused;

    public DeviceManager() : this([new HidApiDeviceSource()])
    {
    }

    public DeviceManager(IEnumerable<IDeviceSource> sources)
    {
        _sources = [.. sources];
        _pollTimer = new Timer(_ => Scan(), null, Timeout.Infinite, Timeout.Infinite);
        _debounceTimer = new Timer(_ => Scan(), null, Timeout.Infinite, Timeout.Infinite);
        _notifier.Changed += () => _debounceTimer.Change(NotifyDebounce, Timeout.InfiniteTimeSpan);
    }

    public event Action<ControllerSession>? Connected;
    public event Action<ControllerSession, string>? Disconnected;

    /// <summary>A device was found but could not be opened (e.g. another app holds it exclusively).</summary>
    public event Action<HidDeviceInfo, string>? OpenFailed;

    /// <summary>True when instant hotplug notifications are active (otherwise only polling).</summary>
    public bool InstantHotplug => _notifier.IsActive;

    public IReadOnlyList<ControllerSession> Sessions
    {
        get
        {
            lock (_lock) return [.. _sessions.Values];
        }
    }

    public void Start()
    {
        if (_sources.Any(s => s is HidApiDeviceSource)) _notifier.Start();
        _pollTimer.Change(TimeSpan.Zero, Poll);
    }

    /// <summary>How often to look for controllers without being told.</summary>
    private TimeSpan Poll => _notifier.IsActive ? BackupPollInterval : PollInterval;

    /// <summary>Lists supported real controllers without opening them.</summary>
    public static IReadOnlyList<HidDeviceInfo> EnumerateSupported() => new HidApiDeviceSource().Enumerate();

    /// <summary>
    /// Lets every controller go (another Windows user took over the screen); <see cref="Resume"/> finds them again.
    /// Disconnected fires for each.
    /// </summary>
    public void Pause()
    {
        List<ControllerSession> all;
        lock (_lock)
        {
            if (_disposed || _paused) return;
            _paused = true;
            all = [.. _sessions.Values];
            _sessions.Clear();
        }
        _pollTimer.Change(Timeout.Infinite, Timeout.Infinite);
        _debounceTimer.Change(Timeout.Infinite, Timeout.Infinite);
        foreach (var s in all) Remove(s, "another Windows user has the screen");
    }

    /// <summary>After <see cref="Pause"/>: looks for controllers again.</summary>
    public void Resume()
    {
        lock (_lock)
        {
            if (_disposed || !_paused) return;
            _paused = false;
        }
        _pollTimer.Change(TimeSpan.Zero, Poll);
    }

    public void Scan()
    {
        lock (_lock)
        {
            if (_paused) return;
        }
        if (Interlocked.Exchange(ref _scanning, 1) != 0)
        {
            // A scan is running; make sure another one follows so a late arrival is not missed.
            _debounceTimer.Change(NotifyDebounce, Timeout.InfiniteTimeSpan);
            return;
        }
        try
        {
            var present = new List<(IDeviceSource Source, HidDeviceInfo Info)>();
            foreach (var source in _sources)
            {
                try
                {
                    present.AddRange(source.Enumerate().Select(i => (source, i)));
                }
                catch (Exception ex) when (ex is HidException or DllNotFoundException or IOException)
                {
                    Log.Warning(ex, "Device source {Source} failed to enumerate", source.GetType().Name);
                }
            }
            var presentPaths = new HashSet<string>(present.Select(d => d.Info.Path), StringComparer.OrdinalIgnoreCase);

            List<ControllerSession> gone;
            lock (_lock)
            {
                if (_disposed) return;
                gone = [.. _sessions.Values.Where(s => !presentPaths.Contains(s.Path) || !s.IsConnected)];
                foreach (var s in gone) _sessions.Remove(s.Path);
            }
            foreach (var s in gone) Remove(s, "device removed");

            foreach (var (source, info) in present)
            {
                lock (_lock)
                {
                    if (_sessions.ContainsKey(info.Path)) continue;
                    if (_failedPaths.TryGetValue(info.Path, out var failedAt) && DateTime.UtcNow - failedAt < RetryOpenAfter)
                        continue;
                }
                TryOpen(source, info);
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Device scan failed");
        }
        finally
        {
            Volatile.Write(ref _scanning, 0);
        }
    }

    private void TryOpen(IDeviceSource source, HidDeviceInfo info)
    {
        var kind = SonyIds.KindOf(info.ProductId)!.Value;
        try
        {
            var session = ControllerSession.Start(source.Open(info), kind);
            session.Disconnected += OnSessionDisconnected;
            lock (_lock)
            {
                if (_disposed || _paused)
                {
                    // Disposed or paused while it opened: let it go again.
                    session.Disconnected -= OnSessionDisconnected;
                    session.Dispose();
                    return;
                }
                _sessions[info.Path] = session;
                _failedPaths.Remove(info.Path);
            }
            if (!session.IsSimulated)
            {
                // The controller's serial number and MAC never reach a log line or a diagnostics zip.
                Logging.AppLog.Masker.RegisterSecret(info.SerialNumber);
                Logging.AppLog.Masker.RegisterSecret(session.Info.MacAddress?.Replace(":", "", StringComparison.Ordinal));
            }
            Log.Information("Connected {Kind} over {Transport}{Sim}", session.Kind, session.Transport,
                session.IsSimulated ? " (simulated)" : "");
            Connected?.Invoke(session);
        }
        catch (Exception ex)
        {
            bool firstFailure;
            lock (_lock)
            {
                firstFailure = !_failedPaths.ContainsKey(info.Path);
                _failedPaths[info.Path] = DateTime.UtcNow;
            }
            // Another program may let go of it soon: look again then, without waiting for the next poll.
            if (_notifier.IsActive) _debounceTimer.Change(RetryOpenAfter + NotifyDebounce, Timeout.InfiniteTimeSpan);
            if (firstFailure)
            {
                Log.Warning(ex, "Cannot open {Kind}", kind);
                OpenFailed?.Invoke(info, ex.Message);
            }
        }
    }

    private void OnSessionDisconnected(ControllerSession session, string reason)
    {
        // Called on the session's I/O thread: hand off disposal to the pool.
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                bool removed;
                lock (_lock) removed = _sessions.Remove(session.Path);
                if (removed) Remove(session, reason);
            }
            catch (Exception ex)
            {
                // A handler's error on a pool thread would end the process.
                Log.Error(ex, "Removing {Kind} failed", session.Kind);
            }
        });
    }

    /// <summary>
    /// Tells everyone first, then closes the device: emulation, haptics and lighting let go of the session (a virtual
    /// DualSense may be asking it for a feature report) before its handle closes.
    /// </summary>
    private void Remove(ControllerSession session, string reason)
    {
        session.Disconnected -= OnSessionDisconnected;
        Log.Information("Removed {Kind}/{Transport}: {Reason}", session.Kind, session.Transport, reason);
        try
        {
            Disconnected?.Invoke(session, reason);
        }
        finally
        {
            session.Dispose();
        }
    }

    public void Dispose()
    {
        List<ControllerSession> all;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            all = [.. _sessions.Values];
            _sessions.Clear();
        }
        _notifier.Dispose();
        _pollTimer.Dispose();
        _debounceTimer.Dispose();
        foreach (var s in all)
        {
            s.Disconnected -= OnSessionDisconnected;
            s.Dispose();
        }
    }
}
