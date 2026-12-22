namespace SenseBridge.Recovery;

/// <summary>
/// Decides when an error deserves a box on screen: one box at a time, and the same error at most once in a while. A
/// fault in code that runs every frame would otherwise stack dozens of boxes (a message box keeps the frames coming).
/// </summary>
public sealed class ErrorThrottle(Func<long> clockMs, long quietMs = 10_000)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, long> _shown = [];
    private bool _open;

    /// <summary>Whether to show a box for this error now. After true, call <see cref="Closed"/> when the box closes.</summary>
    public bool ShouldShow(string key)
    {
        lock (_lock)
        {
            if (_open) return false;
            var now = clockMs();
            if (_shown.TryGetValue(key, out var at) && now - at < quietMs) return false;
            _shown[key] = now;
            _open = true;
            return true;
        }
    }

    public void Closed()
    {
        lock (_lock) _open = false;
    }

    /// <summary>What makes two errors "the same": type, message and the method that threw.</summary>
    public static string KeyOf(Exception ex)
    {
        ArgumentNullException.ThrowIfNull(ex);
        return $"{ex.GetType().FullName}|{ex.Message}|{ex.TargetSite?.DeclaringType?.FullName}.{ex.TargetSite?.Name}";
    }
}
