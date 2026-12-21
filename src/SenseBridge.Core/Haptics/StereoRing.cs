namespace SenseBridge.Haptics;

/// <summary>
/// Stereo frames waiting between a source's thread and the render thread; it absorbs the two clocks' drift. When full,
/// the oldest frame gives way. Not thread-safe: the player's lock guards it. Allocates only when created.
/// </summary>
internal sealed class StereoRing(int capacity)
{
    private readonly float[] _data = new float[capacity * 2];
    private int _read;

    public int Count { get; private set; }

    /// <summary>Frames lost because the source ran ahead.</summary>
    public long Dropped { get; private set; }

    public void Write(float l, float r)
    {
        if (Count == capacity)
        {
            _read = (_read + 1) % capacity;
            Count--;
            Dropped++;
        }
        var at = (_read + Count) % capacity * 2;
        _data[at] = l;
        _data[at + 1] = r;
        Count++;
    }

    public bool Read(out float l, out float r)
    {
        if (Count == 0)
        {
            l = r = 0;
            return false;
        }
        l = _data[_read * 2];
        r = _data[_read * 2 + 1];
        _read = (_read + 1) % capacity;
        Count--;
        return true;
    }

    /// <summary>More than <paramref name="limit"/> frames waiting (a burst after a stall, a faster clock): back to <paramref name="target"/>.</summary>
    public void Trim(int target, int limit)
    {
        if (Count <= limit) return;
        var drop = Count - target;
        _read = (_read + drop) % capacity;
        Count -= drop;
        Dropped += drop;
    }
}

/// <summary>Linear interpolation from a source's rate to the player's, one source at a time.</summary>
internal struct Resampler
{
    private double _phase;
    private float _lastL, _lastR;

    /// <summary>One source frame in; <paramref name="step"/> = source rate / player rate.</summary>
    public void Feed(float l, float r, double step, StereoRing ring)
    {
        while (_phase < 1)
        {
            var t = (float)_phase;
            ring.Write(_lastL + (l - _lastL) * t, _lastR + (r - _lastR) * t);
            _phase += step;
        }
        _phase -= 1;
        (_lastL, _lastR) = (l, r);
    }
}
