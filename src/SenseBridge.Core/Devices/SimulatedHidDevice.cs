using System.Diagnostics;
using SenseBridge.Diagnostics;
using SenseBridge.Hid;
using SenseBridge.Threading;

namespace SenseBridge.Devices;

/// <summary>
/// <see cref="IHidDevice"/> that replays recorded input reports at their original pace, looping forever.
/// Output reports are accepted and counted. Feature reports are not available (protocols fall back to nominal values).
/// </summary>
public sealed class SimulatedHidDevice : IHidDevice
{
    private readonly IReadOnlyList<SessionRecord> _inputs;
    private readonly double _loopLengthMs;
    private readonly long _start = Stopwatch.GetTimestamp();
    private readonly HighResolutionTimer _timer = new();
    private long _index;
    private long _outputs;
    private volatile bool _disposed;
    private volatile bool _unplugged;

    public SimulatedHidDevice(HidDeviceInfo info, IReadOnlyList<SessionRecord> inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        if (inputs.Count == 0) throw new ArgumentException("The session log has no input reports.", nameof(inputs));
        Info = info;
        _inputs = inputs;
        var first = inputs[0].TimeMs;
        var last = inputs[^1].TimeMs;
        var step = inputs.Count > 1 ? (last - first) / (inputs.Count - 1) : 4;
        _loopLengthMs = last - first + step;
    }

    public HidDeviceInfo Info { get; }

    /// <summary>Output reports written by the session (what the app would send to a real controller).</summary>
    public long OutputsWritten => Interlocked.Read(ref _outputs);

    /// <summary>The cable is pulled: every later call fails as on a real controller that is gone.</summary>
    public void Unplug() => _unplugged = true;

    /// <summary>The session let go of the device (<see cref="Dispose"/>).</summary>
    public bool IsClosed => _disposed;

    public int Read(Span<byte> buffer, int timeoutMs)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ThrowIfUnplugged();
        var loop = _index / _inputs.Count;
        var record = _inputs[(int)(_index % _inputs.Count)];
        var dueMs = loop * _loopLengthMs + (record.TimeMs - _inputs[0].TimeMs);
        var nowMs = Stopwatch.GetElapsedTime(_start).TotalMilliseconds;

        var waitMs = dueMs - nowMs;
        if (waitMs > timeoutMs)
        {
            _timer.Wait(timeoutMs);
            ThrowIfUnplugged();
            return 0;
        }
        _timer.Wait(waitMs);
        ThrowIfUnplugged();

        var n = Math.Min(buffer.Length, record.Data.Length);
        record.Data.AsSpan(0, n).CopyTo(buffer);
        _index++;
        return n;
    }

    public void Write(ReadOnlySpan<byte> report)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ThrowIfUnplugged();
        Interlocked.Increment(ref _outputs);
    }

    public int GetFeature(Span<byte> buffer)
    {
        ThrowIfUnplugged();
        return 0;
    }

    private void ThrowIfUnplugged()
    {
        if (_unplugged) throw new HidException("The device was disconnected.");
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Dispose();
    }
}
