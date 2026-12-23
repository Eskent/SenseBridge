using SenseBridge.Devices;
using SenseBridge.Virtual;
using Serilog;
using UsbIp = SenseBridge.Virtual.UsbIp;

namespace SenseBridge.Host;

/// <summary>
/// Virtual controllers in the host (SPEC §10.2): one <see cref="EmulationSession"/> per controller, as the active
/// profile asks. The host's own exe stays on HidHide's allow list, so it keeps reading the real controller while
/// games only see the virtual one. A session gets its input from the controller's <see cref="InputPipeline"/>
/// (through <paramref name="connect"/>), already mapped by the profile.
/// </summary>
internal sealed class EmulationService(HidHideService hidHide, LightingService output, Action<ControllerSession, IInputSink?> connect,
    Action<ControllerSession, UsbIp.DualSenseDevice?> gameSound) : IDisposable
{
    private bool _toldHidHideMissing;

    private const int MaxSlots = 8;
    private readonly Lock _lock = new();
    private readonly Dictionary<int, (EmulationSession Session, ControllerSession Controller, int Slot)> _active = [];

    /// <summary>The game's rumble and lightbar for one controller, into the host's output composer.</summary>
    private sealed class Feedback(LightingService output, ControllerSession controller) : IGameFeedback
    {
        public void Rumble(byte large, byte small) => output.SetGameRumble(controller, large, small);
        public void Lightbar(byte r, byte g, byte b) => output.SetGameLightbar(controller, r, g, b);
        public void DualSense(in DualSenseGameOutput game) => output.SetGameDualSense(controller, game);
        public void Clear() => output.ClearGame(controller);
    }
    private readonly HashSet<int> _starting = [];

    /// <summary>
    /// A controller's emulation changed: id, mode now, whether the real one is hidden, and an error code or null:
    /// <c>demo</c>, <c>usbip-missing</c>, <c>usbip-unsafe</c>, <c>usbip-unknown</c>, <c>detached</c>,
    /// <c>failed:</c> + a <see cref="Diagnostics.FailureCode"/> (the system's message goes to the log).
    /// </summary>
    public event Action<int, EmulationMode, bool, string?>? Changed;

    public EmulationMode ModeOf(int controllerId)
    {
        lock (_lock) return _active.TryGetValue(controllerId, out var a) ? a.Session.Mode : EmulationMode.Off;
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
            if (_active.TryGetValue(controller.Id, out var running) && running.Session.Mode == mode) return;
            if (!_starting.Add(controller.Id)) return;
        }
        // Switching between Xbox 360 and DualShock 4: the old virtual pad goes first.
        Stop(controller.Id, null);
        try
        {
            var usbip = UsbIp.UsbIpWin2.State(out _);
            if (usbip != UsbIp.UsbIpWin2State.Ready)
            {
                Changed?.Invoke(controller.Id, EmulationMode.Off, false, usbip switch
                {
                    UsbIp.UsbIpWin2State.NotInstalled => "usbip-missing",
                    UsbIp.UsbIpWin2State.Refused => "usbip-unsafe",
                    _ => "usbip-unknown",
                });
                return;
            }
            var slot = FreeSlot();
            // A virtual DualSense brings a sound device: Windows must not make it the PC's default.
            var audioGuard = mode == EmulationMode.DualSense && OperatingSystem.IsWindows() ? SenseBridge.Audio.AudioDefaultsGuard.Snapshot() : null;
            var session = EmulationSession.Start(controller, mode, hidHide, Environment.ProcessPath!, slot,
                new Feedback(output, controller), ownSink: false);
            if (audioGuard is not null) WatchAudioDefaults(audioGuard);
            // The driver dropped the device (on its connection thread): clean up elsewhere.
            session.Detached += () => ThreadPool.QueueUserWorkItem(_ => Stop(controller.Id, "detached"));
            lock (_lock) _active[controller.Id] = (session, controller, slot);
            connect(controller, session);
            if (session.DualSenseDevice is { } device) gameSound(controller, device);
            // Without HidHide games see both controllers: say so once a run, but emulate anyway (some games only want one pad).
            var missing = !session.Hidden && hidHide.State == HidHideState.NotInstalled && !_toldHidHideMissing;
            if (missing) _toldHidHideMissing = true;
            Changed?.Invoke(controller.Id, mode, session.Hidden, missing ? "hidhide-missing" : null);
        }
        catch (HidHideBusyException ex)
        {
            Log.Warning(ex, "Emulation for {Kind} not started: HidHide is held by another program", controller.Kind);
            Changed?.Invoke(controller.Id, EmulationMode.Off, false, "hidhide-busy");
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or TimeoutException
                                       or System.ComponentModel.Win32Exception or System.Net.Sockets.SocketException)
        {
            Log.Error(ex, "Emulation for {Kind} could not start", controller.Kind);
            Changed?.Invoke(controller.Id, EmulationMode.Off, false, "failed:" + Diagnostics.FailureCode.Of(ex));
        }
        finally
        {
            lock (_lock) _starting.Remove(controller.Id);
        }
    }

    /// <summary>Windows sets up the new sound device over a few seconds: put the defaults back whenever it moves them.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void WatchAudioDefaults(SenseBridge.Audio.AudioDefaultsGuard guard) => _ = Task.Run(async () =>
    {
        foreach (var delay in (int[])[500, 1000, 1500, 2000, 3000, 5000])
        {
            await Task.Delay(delay).ConfigureAwait(false);
            if (guard.Restore() > 0) Log.Information("Windows made the virtual DualSense a default sound device; the previous one is back");
        }
    });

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
        ControllerSession controller;
        lock (_lock)
        {
            if (!_active.Remove(controllerId, out var a)) return;
            (session, controller) = (a.Session, a.Controller);
        }
        connect(controller, null);
        if (session.DualSenseDevice is not null) gameSound(controller, null);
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
