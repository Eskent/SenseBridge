using SenseBridge.Hid;

namespace SenseBridge.Protocol;

/// <summary>Static facts about a connected controller, read once from feature reports.</summary>
public sealed record ControllerInfo(
    ControllerKind Kind,
    Transport Transport,
    string? MacAddress,
    string? FirmwareVersion,
    string? HardwareVersion,
    bool CalibrationOk);

/// <summary>Per-device protocol: parses input and builds output. Holds per-device state (calibration, BT seq).</summary>
public interface IControllerProtocol
{
    ControllerKind Kind { get; }
    Transport Transport { get; }

    /// <summary>Size of the buffer the reader should pass to HID read.</summary>
    int InputBufferSize { get; }

    /// <summary>Exact size of the output report produced by <see cref="BuildOutput"/>.</summary>
    int OutputReportSize { get; }

    /// <summary>Sensor calibration read by <see cref="Initialize"/> (nominal when the controller gave none).</summary>
    SensorCalibration Calibration { get; }

    /// <summary>Reads feature reports (calibration also switches BT to full mode). Not on the hot path.</summary>
    ControllerInfo Initialize(IHidDevice device);

    /// <summary>Parses one input report into <paramref name="state"/>. Returns false for unknown/invalid reports.</summary>
    bool TryParseInput(ReadOnlySpan<byte> report, ref ControllerState state);

    /// <summary>Builds an output report. Not thread-safe: call from the writer thread only.</summary>
    void BuildOutput(in OutputState output, Span<byte> report);
}
