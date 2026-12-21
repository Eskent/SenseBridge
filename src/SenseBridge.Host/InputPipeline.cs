using System.Diagnostics;
using SenseBridge.Devices;
using SenseBridge.Mapping;
using SenseBridge.Protocol;

namespace SenseBridge.Host;

/// <summary>
/// A controller's input in the host: each report goes through the active profile's mapping, then to the virtual
/// controller if one stands in for it (ARCHITECTURE.md "Virtual devices"). Runs on the controller's read thread and
/// allocates nothing. A profile that changes nothing costs one reference compare.
/// </summary>
internal sealed class InputPipeline : IInputSink, IDisposable
{
    private readonly MappingEngine _engine;
    private readonly PausableInjector _output;
    private readonly Lock _gate = new();
    private volatile CompiledProfile _profile;
    private volatile IInputSink? _virtual;
    private volatile bool _pauseRequested;
    private ControllerState _mapped;
    private bool _disposed;
    private bool _muteDown;

    public InputPipeline(IInputInjector injector, IProfileSwitcher? switcher, CompiledProfile profile)
    {
        _output = new PausableInjector(injector);
        _engine = new MappingEngine(_output, switcher);
        _profile = profile;
    }

    /// <summary>
    /// Keys and mouse from the profile pause while the window has the controller (SPEC §8.10). Whatever was held is let
    /// go first, so nothing sticks. Set from any thread; applied on the next report.
    /// </summary>
    public bool KeysPaused
    {
        get => _pauseRequested;
        set => _pauseRequested = value;
    }

    /// <summary>The profile the next report is mapped with. Set from any thread.</summary>
    public CompiledProfile Profile
    {
        get => _profile;
        set => _profile = value;
    }

    /// <summary>Haptics from the controller's own buttons, triggers and sticks (raw input, before mapping).</summary>
    public Haptics.InputHaptics? Haptics { get; set; }

    /// <summary>The Mute button went down while the profile leaves it alone (called on the read thread; must not block).</summary>
    public Action? MutePressed { get; set; }

    /// <summary>The virtual controller (an emulation session), or null when games see the real one.</summary>
    public IInputSink? Virtual
    {
        get => _virtual;
        set => _virtual = value;
    }

    public void OnInput(in ControllerState state)
    {
        var profile = _profile;
        var target = _virtual;
        var mute = (state.Buttons & Buttons.Mute) != 0;
        if (mute && !_muteDown && profile.MuteIsFree) MutePressed?.Invoke();
        _muteDown = mute;
        Haptics?.OnInput(state);
        if (profile.IsIdentity && ReferenceEquals(_engine.Profile, profile))
        {
            target?.OnInput(state);
            return;
        }
        // The lock is only ever contended by Dispose: it keeps a key from being pressed after everything was released.
        lock (_gate)
        {
            if (_disposed) return;
            var pause = _pauseRequested;
            if (pause != _output.Paused)
            {
                if (pause) _engine.ReleaseAll();
                _output.Paused = pause;
            }
            _engine.Map(profile, state, ref _mapped, Stopwatch.GetTimestamp());
        }
        target?.OnInput(_mapped);
    }

    /// <summary>The controller is gone or the host exits: let go of every key and mouse button.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _output.Paused = false;
            _engine.ReleaseAll();
        }
    }

    /// <summary>Drops keyboard and mouse output while paused. Read thread only.</summary>
    private sealed class PausableInjector(IInputInjector inner) : IInputInjector
    {
        public bool Paused;

        public void Key(in KeyStroke key, bool down)
        {
            if (!Paused) inner.Key(key, down);
        }

        public void MouseButton(SenseBridge.Profiles.MouseAction button, bool down)
        {
            if (!Paused) inner.MouseButton(button, down);
        }

        public void Wheel(int notches)
        {
            if (!Paused) inner.Wheel(notches);
        }

        public void Move(int dx, int dy)
        {
            if (!Paused) inner.Move(dx, dy);
        }
    }
}
