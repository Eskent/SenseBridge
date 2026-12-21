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
internal sealed class InputPipeline(IInputInjector injector, IProfileSwitcher? switcher, CompiledProfile profile) : IInputSink, IDisposable
{
    private readonly MappingEngine _engine = new(injector, switcher);
    private readonly Lock _gate = new();
    private volatile CompiledProfile _profile = profile;
    private volatile IInputSink? _virtual;
    private ControllerState _mapped;
    private bool _disposed;

    /// <summary>The profile the next report is mapped with. Set from any thread.</summary>
    public CompiledProfile Profile
    {
        get => _profile;
        set => _profile = value;
    }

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
        if (profile.IsIdentity && ReferenceEquals(_engine.Profile, profile))
        {
            target?.OnInput(state);
            return;
        }
        // The lock is only ever contended by Dispose: it keeps a key from being pressed after everything was released.
        lock (_gate)
        {
            if (_disposed) return;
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
            _engine.ReleaseAll();
        }
    }
}
