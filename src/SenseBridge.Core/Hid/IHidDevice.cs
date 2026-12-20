namespace SenseBridge.Hid;

/// <summary>Transport-neutral HID device. All methods use report-ID-prefixed buffers.</summary>
public interface IHidDevice : IDisposable
{
    HidDeviceInfo Info { get; }

    /// <summary>Reads one input report. Returns bytes read, 0 on timeout. Throws <see cref="HidException"/> on failure.</summary>
    int Read(Span<byte> buffer, int timeoutMs);

    /// <summary>Writes one output report (buffer[0] = report ID).</summary>
    void Write(ReadOnlySpan<byte> report);

    /// <summary>Reads a feature report; buffer[0] must hold the report ID. Returns bytes read incl. ID.</summary>
    int GetFeature(Span<byte> buffer);
}

public sealed class HidException(string message) : IOException(message);
