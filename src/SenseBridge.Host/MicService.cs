using SenseBridge.Audio;
using Serilog;

namespace SenseBridge.Host;

/// <summary>
/// The controller's Mute button as the PC's microphone mute (SPEC §10.8): a press on any controller mutes the default
/// recording devices, the next one unmutes them, and every controller's mute light shows it. The press arrives on a
/// read thread and only wakes this service's thread, which talks to Windows. The mute is journaled, so exit, a crash
/// or Panic restore give the microphone back (<see cref="MicrophoneMute"/>).
/// </summary>
internal sealed class MicService : IDisposable
{
    private readonly MicrophoneMute _mute;
    private readonly LightingService _lighting;
    private readonly Func<bool> _enabled;
    private readonly AutoResetEvent _wake = new(false);
    private readonly Thread _thread;
    private volatile bool _pressed, _stopping;

    public MicService(MicrophoneMute mute, LightingService lighting, Func<bool> enabled)
    {
        _mute = mute;
        _lighting = lighting;
        _enabled = enabled;
        _thread = new Thread(Work) { IsBackground = true, Name = "SB microphone" };
        _thread.Start();
    }

    /// <summary>The microphone was muted or unmuted (true = muted).</summary>
    public event Action<bool>? Changed;

    public bool Muted => _mute.Muted;

    /// <summary>The Mute button went down (a read thread: no blocking, no allocation).</summary>
    public void Pressed()
    {
        _pressed = true;
        _wake.Set();
    }

    /// <summary>Settings changed: switched off, the microphone comes back.</summary>
    public void SettingsChanged() => _wake.Set();

    private void Work()
    {
        while (!_stopping)
        {
            _wake.WaitOne();
            if (_stopping) return;
            try
            {
                var before = _mute.Muted;
                if (!_enabled()) _mute.Release();
                else if (_pressed) _mute.Toggle();
                _pressed = false;
                var now = _mute.Muted;
                _lighting.SetMicMuted(now);
                if (now != before) Changed?.Invoke(now);
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidCastException or IOException)
            {
                Log.Warning(ex, "The microphone could not be muted");
            }
        }
    }

    public void Dispose()
    {
        _stopping = true;
        _wake.Set();
        _thread.Join(1000);
        _mute.Release();
        _wake.Dispose();
    }
}
