using SenseBridge.Diagnostics;
using SenseBridge.Protocol;

namespace SenseBridge.Devices;

/// <summary>Live numbers about one controller, sampled about 10 times a second.</summary>
public sealed record ControllerStats(
    RateStats Input,
    long OutputReports,
    LatencyStats Processing,
    long ReaderAllocatedBytes,
    byte[] LastInput,
    byte[] LastOutput)
{
    public static ControllerStats Empty { get; } = new(default, 0, default, 0, [], []);
}

/// <summary>
/// What the UI needs from a controller, whether it lives in this process (<see cref="ControllerSession"/>)
/// or in SenseBridge.Host behind the pipe.
/// </summary>
public interface IControllerView
{
    int Id { get; }
    ControllerKind Kind { get; }
    Transport Transport { get; }
    bool IsSimulated { get; }
    ControllerInfo Info { get; }

    /// <summary>Changes whenever new input is available.</summary>
    int StateVersion { get; }

    /// <summary>Changes whenever the output (lights, rumble, triggers) changed.</summary>
    int OutputVersion { get; }

    ControllerState GetState();

    OutputState GetOutput();

    ControllerStats Stats { get; }
}
