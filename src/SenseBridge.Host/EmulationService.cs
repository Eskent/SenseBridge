using SenseBridge.Devices;
using SenseBridge.Virtual;
using Serilog;

namespace SenseBridge.Host;

/// <summary>
/// Virtual controllers in the host (SPEC §10.2): one <see cref="EmulationSession"/> per controller that the window
/// (or Panic restore) switched. The host's own exe stays on HidHide's allow list, so it keeps reading the real
/// controller while games only see the virtual one.
/// </summary>
internal sealed class EmulationService(HidHideService hidHide, LightingService output) : IDisposable
{
    private const int MaxSlots = 8;
    private readonly Lock _lock = new();
    private readonly Dictionary<int, (EmulationSession Session, int Slot)> _active = [];
    private readonly HashSet<int> _starting = [];

    /// <summary>A controller's emulation changed: id, mode now, whether the real one is hidden, an error or null.</summary>
    public event Action<int, EmulationMode, bool, string?>? Changed;

    public EmulationMode ModeOf(int controllerId)
    {
        lock (_lock) return _active.ContainsKey(controllerId) ? EmulationMode.Xbox360 : EmulationMode.Off;
    }

    public bool HiddenOf(int controllerId)
    {
        lock (_lock) return _active.TryGetValue(controllerId, out var a) && a.Session.Hidden;
    }

    public void Set(ControllerSession controller, EmulationMode mode)
    {
        if (mode == EmulationMode.Off)
        {
            Stop(controller.Id, null);
            return;
        }
        if (controller.IsSimulated)
        {
            Changed?.Invoke(controller.Id, EmulationMode.Off, false, "demo");
            return;
        }
        lock (_lock)
        {
            if (_active.ContainsKey(controller.Id) || !_starting.Add(controller.Id)) return;
        }
        try
        {
            var slot = FreeSlot();
            var session = EmulationSession.Start(controller, hidHide, Environment.ProcessPath!, slot,
                (left, right) => output.SetGameRumble(controller, left, right));
            // The driver dropped the device (on its connection thread): clean up elsewhere.
            session.Detached += () => ThreadPool.QueueUserWorkItem(_ => Stop(controller.Id, "detached"));
            lock (_lock) _active[controller.Id] = (session, slot);
            Changed?.Invoke(controller.Id, EmulationMode.Xbox360, session.Hidden, null);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or TimeoutException
                                       or System.ComponentModel.Win32Exception or System.Net.Sockets.SocketException)
        {
            Log.Error(ex, "Emulation for {Kind} could not start", controller.Kind);
            Changed?.Invoke(controller.Id, EmulationMode.Off, false, ex.Message);
        }
        finally
        {
            lock (_lock) _starting.Remove(controller.Id);
        }
    }

    /// <summary>The controller went away: its virtual one goes too.</summary>
    public void Remove(ControllerSession controller) => Stop(controller.Id, null);

    /// <summary>Unplugs every virtual controller and shows the real ones again (exit, Panic restore).</summary>
    public void StopAll()
    {
        int[] ids;
        lock (_lock) ids = [.. _active.Keys];
        foreach (var id in ids) Stop(id, null);
    }

    private void Stop(int controllerId, string? reason)
    {
        EmulationSession? session;
        lock (_lock)
        {
            if (!_active.Remove(controllerId, out var a)) return;
            session = a.Session;
        }
        session.Dispose();
        Changed?.Invoke(controllerId, EmulationMode.Off, false, reason);
    }

    private int FreeSlot()
    {
        lock (_lock)
        {
            for (var slot = 1; slot <= MaxSlots; slot++)
                if (_active.Values.All(a => a.Slot != slot)) return slot;
        }
        throw new InvalidOperationException("All virtual controller slots are in use.");
    }

    public void Dispose() => StopAll();
}
