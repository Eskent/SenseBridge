using SenseBridge.Protocol;

namespace SenseBridge.Devices;

/// <summary>Receives each input report of a controller on its read thread (see <see cref="ControllerSession.InputSink"/>).</summary>
public interface IInputSink
{
    /// <summary>Called for every parsed report. Hot path: no blocking, no allocations, no exceptions.</summary>
    void OnInput(in ControllerState state);
}
