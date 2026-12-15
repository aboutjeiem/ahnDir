namespace Explorer.Core.Util;

/// <summary>
/// Fixed-capacity, thread-safe least-recently-used cache.
/// </summary>
/// <remarks>
/// Written by hand rather than leaning on <c>MemoryCache</c> because this sits on the
/// thumbnail path: it is read from the UI thread for every realized row and written from
/// the image workers. What we need is a hard item cap and O(1) touch, not expiry
/// policies, size estimation or a background scan timer.
/// <para>
/// A single lock is deliberate. Every operation is a dictionary hit plus two linked-list
/// pointer swaps, so contention between a handful of threads is cheaper than the
/// allocation and indirection a striped or lock-free design would add.
/// </para>
/// </remarks>
public sealed class LruCache<TKey, TValue> where TKey : notnull
{
    private readonly int _capacity;
    private readonly Dictionary<TKey, LinkedListNode<Entry>> _map;

    /// <summary>Most recently used at the head, eviction victim at the tail.</summary>
    private readonly LinkedList<Entry> _order = new();

    private readonly object _gate = new();

    public LruCache(int capacity, IEqualityComparer<TKey>? comparer = null)
    {
        if (capacity < 1) throw new ArgumentOutOfRangeException(nameof(capacity));

        _capacity = capacity;
        _map = new Dictionary<TKey, LinkedListNode<Entry>>(capacity, comparer);
    }

    public int Count
    {
        get { lock (_gate) return _map.Count; }
    }

    public bool TryGet(TKey key, out TValue value)
    {
        lock (_gate)
        {
            if (!_map.TryGetValue(key, out var node))
            {
                value = default!;
                return false;
            }

            // Touch: move to the head so it survives the next eviction.
            _order.Remove(node);
            _order.AddFirst(node);

            value = node.Value.Value;
            return true;
        }
    }

    public void Set(TKey key, TValue value)
    {
        lock (_gate)
        {
            if (_map.TryGetValue(key, out var existing))
            {
                existing.Value = new Entry(key, value);
                _order.Remove(existing);
                _order.AddFirst(existing);
                return;
            }

            var node = new LinkedListNode<Entry>(new Entry(key, value));
            _order.AddFirst(node);
            _map[key] = node;

            if (_map.Count <= _capacity) return;

            var victim = _order.Last;
            if (victim is null) return;

            _order.RemoveLast();
            _map.Remove(victim.Value.Key);
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _map.Clear();
            _order.Clear();
        }
    }

    private readonly struct Entry(TKey key, TValue value)
    {
        public TKey Key { get; } = key;
        public TValue Value { get; } = value;
    }
}
