namespace ShepherdTerm.Core.Terminal;

/// <summary>
/// A fixed-capacity circular buffer for terminal scrollback lines.
/// Provides O(1) Add and RemoveOldest operations, avoiding the O(n)
/// cost of List&lt;T&gt;.RemoveAt(0).
/// </summary>
public sealed class ScrollbackBuffer<T>
{
    private T[] _items;
    private int _head; // Index of the oldest item
    private int _count;

    public int Count => _count;
    public int Capacity => _items.Length;

    public ScrollbackBuffer(int capacity)
    {
        _items = new T[Math.Max(1, capacity)];
    }

    public T this[int index]
    {
        get
        {
            if (index < 0 || index >= _count)
                throw new ArgumentOutOfRangeException(nameof(index));
            return _items[(_head + index) % _items.Length];
        }
    }

    /// <summary>
    /// Adds an item to the end. If at capacity, the oldest item is overwritten.
    /// </summary>
    public void Add(T item) => Add(item, out _);

    /// <summary>
    /// Adds an item to the end. Returns true when the buffer was full and the oldest item was
    /// dropped to make room; <paramref name="dropped"/> is that item (so callers can reuse it).
    /// </summary>
    public bool Add(T item, out T? dropped)
    {
        int insertIndex = (_head + _count) % _items.Length;

        if (_count < _items.Length)
        {
            _items[insertIndex] = item;
            _count++;
            dropped = default;
            return false;
        }

        // Buffer is full — the slot to write is the oldest item's; advance head past it.
        dropped = _items[insertIndex];
        _items[insertIndex] = item;
        _head = (_head + 1) % _items.Length;
        return true;
    }

    /// <summary>
    /// Adds all items from the given list.
    /// </summary>
    public void AddRange(IEnumerable<T> items)
    {
        foreach (var item in items)
            Add(item);
    }

    public void Clear()
    {
        Array.Clear(_items, 0, _items.Length);
        _head = 0;
        _count = 0;
    }

    /// <summary>
    /// Copies all items to a new list (in order from oldest to newest).
    /// </summary>
    public List<T> ToList()
    {
        var result = new List<T>(_count);
        for (int i = 0; i < _count; i++)
            result.Add(_items[(_head + i) % _items.Length]);
        return result;
    }
}
