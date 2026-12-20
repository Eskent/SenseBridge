namespace SenseBridge.Threading;

/// <summary>
/// Single-writer, multi-reader snapshot of a plain struct (a seqlock). The writer never blocks and never allocates;
/// readers retry if they raced a write. <typeparamref name="T"/> must not contain references (it is copied while
/// it may be half-written, and the torn copy is thrown away).
/// </summary>
public sealed class StateSnapshot<T> where T : unmanaged
{
    private T _value;
    private int _sequence; // odd while a write is in progress

    public StateSnapshot(T initial = default) => _value = initial;

    /// <summary>Changes every time a new value is published; cheap way for readers to skip unchanged frames.</summary>
    public int Version => Volatile.Read(ref _sequence) >> 1;

    /// <summary>Publishes a new value. Call from one thread only.</summary>
    public void Write(in T value)
    {
        Interlocked.Increment(ref _sequence);
        _value = value;
        Interlocked.Increment(ref _sequence);
    }

    /// <summary>Returns a consistent copy of the latest value.</summary>
    public T Read()
    {
        var spin = new SpinWait();
        while (true)
        {
            var before = Volatile.Read(ref _sequence);
            if ((before & 1) == 0)
            {
                var copy = _value;
                Interlocked.MemoryBarrier();
                if (Volatile.Read(ref _sequence) == before) return copy;
            }
            spin.SpinOnce(sleep1Threshold: -1);
        }
    }
}
