using System.Diagnostics;
using System.Globalization;
using System.Text;
using SenseBridge.Devices;
using SenseBridge.Logging;

namespace SenseBridge.Diagnostics;

/// <summary>
/// Writes every raw report of a session to a text file: "+ms DIR hex". Drains <see cref="ReportRing"/>
/// every 100 ms on a timer, so the I/O threads are never blocked by disk writes.
/// </summary>
public sealed class SessionRecorder : IDisposable
{
    private readonly ControllerSession _session;
    private readonly StreamWriter _writer;
    private readonly Timer _timer;
    private readonly long _start = Stopwatch.GetTimestamp();
    private readonly StringBuilder _line = new(512);
    private readonly Lock _lock = new();
    private long _cursor;
    private bool _disposed;

    public string FilePath { get; }
    public long ReportsWritten { get; private set; }

    public SessionRecorder(ControllerSession session)
    {
        _session = session;
        var dir = Path.Combine(AppLog.DataDirectory, "sessions");
        Directory.CreateDirectory(dir);
        FilePath = Path.Combine(dir, $"session-{DateTime.Now:yyyyMMdd-HHmmss}-{session.Kind}-{session.Transport}.txt");
        _writer = new StreamWriter(FilePath, false, new UTF8Encoding(false));

        var info = session.Info;
        // Header format is read back by SessionLog (simulator, demo mode). No MAC or serial is written.
        _writer.WriteLine($"# SenseBridge session log v2 {DateTime.Now.ToString("O", CultureInfo.InvariantCulture)}");
        _writer.WriteLine($"# kind={info.Kind} transport={info.Transport}");
        _writer.WriteLine($"# fw={info.FirmwareVersion} hw={info.HardwareVersion} calibration={info.CalibrationOk}");
        _writer.WriteLine("# columns: +milliseconds  IN|OUT  report bytes (hex, report ID first)");

        _cursor = session.Reports.Written;
        _timer = new Timer(_ => Drain(), null, 100, 100);
    }

    private void Drain()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _cursor = _session.Reports.CopySince(_cursor, (dir, ts, data) =>
            {
                _line.Clear();
                var ms = (ts - _start) * 1000.0 / Stopwatch.Frequency;
                _line.Append('+').Append(ms.ToString("0.000", CultureInfo.InvariantCulture))
                     .Append(dir == ReportDirection.In ? "  IN  " : "  OUT ");
                foreach (var b in data) _line.Append(b.ToString("X2", CultureInfo.InvariantCulture)).Append(' ');
                _writer.WriteLine(_line);
                ReportsWritten++;
            });
            _writer.Flush();
        }
    }

    public void Dispose()
    {
        _timer.Dispose();
        Drain();
        lock (_lock)
        {
            _disposed = true;
            _writer.Dispose();
        }
    }
}
