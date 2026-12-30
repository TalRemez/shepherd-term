namespace ShepherdTerm.Core.Services;

/// <summary>Lets something happen at most once per <paramref name="interval"/> (e.g. the attention sound). Thread-safe, clock-injectable.</summary>
public sealed class Throttle(TimeSpan interval, Func<DateTimeOffset>? utcNow = null)
{
    private readonly object _lock = new();
    private readonly Func<DateTimeOffset> _now = utcNow ?? (() => DateTimeOffset.UtcNow);
    private DateTimeOffset? _last;

    /// <summary>True (and starts a new interval) when the last allowed call was at least <see cref="Interval"/> ago.</summary>
    public bool TryEnter()
    {
        var now = _now();
        lock (_lock)
        {
            if (_last is { } last && now - last < interval)
                return false;
            _last = now;
            return true;
        }
    }

    public TimeSpan Interval => interval;
}
