using System.Diagnostics;

namespace SenseBridge.Diagnostics;

public enum ReportDirection : byte
{
    In,
    Out,
}

/// <summary>Fixed-size ring of the latest raw reports for hex dumps and session logs. No allocations on Add.</summary>
public sealed class ReportRing
{
    public const int SlotSize = 160;

    private readonly Lock _lock = new();
    private readonly byte[] _data;
    private readonly int[] _lengths;
    private readonly long[] _timestamps;
    private readonly ReportDirection[] _directions;
    private readonly int _capacity;
    private long _written;

    public ReportRing(int capacity = 512)
    {
        _capacity = capacity;
        _data = new byte[capacity * SlotSize];
        _lengths = new int[capacity];
        _timestamps = new long[capacity];
        _directions = new ReportDirection[capacity];
    }

    /// <summary>Total reports ever added; use as a cursor for <see cref="CopySince"/>.</summary>
    public long Written => Interlocked.Read(ref _written);

    public void Add(ReportDirection dir, ReadOnlySpan<byte> report)
    {
        var len = Math.Min(report.Length, SlotSize);
        lock (_lock)
        {
            var slot = (int)(_written % _capacity);
            report[..len].CopyTo(_data.AsSpan(slot * SlotSize, len));
            _lengths[slot] = len;
            _timestamps[slot] = Stopwatch.GetTimestamp();
            _directions[slot] = dir;
            _written++;
        }
    }

    /// <summary>Latest report in one direction, copied into <paramref name="dest"/>. Returns length or 0.</summary>
    public int CopyLatest(ReportDirection dir, Span<byte> dest)
    {
        lock (_lock)
        {
            var first = Math.Max(0, _written - _capacity);
            for (var i = _written - 1; i >= first; i--)
            {
                var slot = (int)(i % _capacity);
                if (_directions[slot] != dir) continue;
                var len = Math.Min(_lengths[slot], dest.Length);
                _data.AsSpan(slot * SlotSize, len).CopyTo(dest);
                return len;
            }
        }
        return 0;
    }

    /// <summary>Calls <paramref name="visit"/> for every report added after <paramref name="cursor"/>. Not for hot paths.</summary>
    public long CopySince(long cursor, Action<ReportDirection, long, ReadOnlySpan<byte>> visit)
    {
        lock (_lock)
        {
            var start = Math.Max(cursor, _written - _capacity);
            for (var i = start; i < _written; i++)
            {
                var slot = (int)(i % _capacity);
                visit(_directions[slot], _timestamps[slot], _data.AsSpan(slot * SlotSize, _lengths[slot]));
            }
            return _written;
        }
    }
}
