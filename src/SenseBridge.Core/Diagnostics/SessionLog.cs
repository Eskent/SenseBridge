using System.Globalization;
using SenseBridge.Protocol;

namespace SenseBridge.Diagnostics;

/// <summary>One raw report from a session log.</summary>
public sealed record SessionRecord(double TimeMs, ReportDirection Direction, byte[] Data);

/// <summary>
/// Reader for session logs written by <see cref="SessionRecorder"/>:
/// <c># kind=DualSense transport=Usb</c> header, then lines <c>+12.345  IN  01 80 7F ...</c>.
/// Unknown or malformed lines are skipped, never thrown on.
/// </summary>
public sealed class SessionLog
{
    public ControllerKind Kind { get; private init; } = ControllerKind.DualSense;
    public Transport Transport { get; private init; } = Transport.Usb;
    public IReadOnlyList<SessionRecord> Records { get; private init; } = [];
    public IReadOnlyList<SessionRecord> Inputs { get; private init; } = [];

    public static SessionLog Load(string path) => Parse(File.ReadLines(path), System.IO.Path.GetFileName(path));

    public static SessionLog Parse(IEnumerable<string> lines, string? fileName = null)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var kind = ControllerKind.DualSense;
        var transport = Transport.Usb;
        var headerSeen = false;

        // v1 logs have no kind/transport header; the file name carries them ("…-DualSense-Usb.txt").
        if (fileName is not null)
        {
            if (fileName.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase)) transport = Transport.Bluetooth;
            if (fileName.Contains("DualSenseEdge", StringComparison.OrdinalIgnoreCase)) kind = ControllerKind.DualSenseEdge;
            else if (fileName.Contains("DualShock4", StringComparison.OrdinalIgnoreCase)) kind = ControllerKind.DualShock4;
        }

        var records = new List<SessionRecord>();
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (line[0] == '#')
            {
                if (!headerSeen && line.Contains("kind=", StringComparison.Ordinal))
                {
                    headerSeen = true;
                    foreach (var part in line.TrimStart('#').Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var kv = part.Split('=', 2);
                        if (kv.Length != 2) continue;
                        if (kv[0] == "kind" && Enum.TryParse<ControllerKind>(kv[1], out var k)) kind = k;
                        if (kv[0] == "transport" && Enum.TryParse<Transport>(kv[1], out var t)) transport = t;
                    }
                }
                continue;
            }
            if (TryParseRecord(line, out var record)) records.Add(record);
        }

        return new SessionLog
        {
            Kind = kind,
            Transport = transport,
            Records = records,
            Inputs = records.Where(r => r.Direction == ReportDirection.In).ToList(),
        };
    }

    private static bool TryParseRecord(string line, out SessionRecord record)
    {
        record = null!;
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3 || parts[0][0] != '+') return false;
        if (!double.TryParse(parts[0].AsSpan(1), NumberStyles.Float, CultureInfo.InvariantCulture, out var ms)) return false;
        ReportDirection dir;
        if (parts[1] == "IN") dir = ReportDirection.In;
        else if (parts[1] == "OUT") dir = ReportDirection.Out;
        else return false;

        var data = new byte[parts.Length - 2];
        for (var i = 2; i < parts.Length; i++)
        {
            if (!byte.TryParse(parts[i], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out data[i - 2])) return false;
        }
        record = new SessionRecord(ms, dir, data);
        return true;
    }
}
