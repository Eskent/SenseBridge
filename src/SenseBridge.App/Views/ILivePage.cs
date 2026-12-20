using SenseBridge.Devices;
using SenseBridge.Protocol;

namespace SenseBridge.App.Views;

/// <summary>What the window's render loop hands the visible page once per frame (at most 60 Hz).</summary>
public readonly struct LiveFrame(IControllerView? session, double seconds, bool stateChanged, bool outputChanged,
    in ControllerState state, in OutputState output)
{
    public IControllerView? Session { get; } = session;

    /// <summary>Seconds since the window opened, for page animations.</summary>
    public double Seconds { get; } = seconds;

    public bool StateChanged { get; } = stateChanged;
    public bool OutputChanged { get; } = outputChanged;
    public ControllerState State { get; } = state;
    public OutputState Output { get; } = output;
}

/// <summary>A page with live drawing. Only the visible page gets frames (SPEC §7.2).</summary>
public interface ILivePage
{
    void OnFrame(in LiveFrame frame);

    /// <summary>The selected controller changed (or went away).</summary>
    void OnSessionChanged(IControllerView? session);

    /// <summary>Body colour, motion and tilt settings changed.</summary>
    void ApplyAppearance(Settings.AppearanceSettings appearance, bool reduceMotion);
}
