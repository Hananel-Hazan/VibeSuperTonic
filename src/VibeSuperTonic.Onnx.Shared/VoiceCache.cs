namespace VibeSuperTonic.Onnx.Shared;

/// <summary>
/// Thread-safe bounded LRU cache for per-voice embeddings, styles, and prompts,
/// automatically invalidating entries when the underlying file's
/// <c>(LastWriteTimeUtc.Ticks, Length)</c> stamp changes on disk.
/// </summary>
public sealed class VoiceCache<T>
{
    private readonly record struct CacheEntry(
        string Key,
        long StampTicks,
        long StampLength,
        T Value);

    private readonly int _maxEntries;
    private readonly object _gate = new();
    private readonly Dictionary<string, LinkedListNode<CacheEntry>> _map;
    private readonly LinkedList<CacheEntry> _lru = new();

    public VoiceCache(int maxEntries, IEqualityComparer<string>? comparer = null)
    {
        if (maxEntries <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxEntries), maxEntries, "maxEntries must be > 0.");
        _maxEntries = maxEntries;
        _map = new Dictionary<string, LinkedListNode<CacheEntry>>(comparer ?? StringComparer.OrdinalIgnoreCase);
    }

    public int MaxEntries => _maxEntries;

    public int Count
    {
        get
        {
            lock (_gate)
                return _map.Count;
        }
    }

    public T GetOrAdd(string key, long stampTicks, long stampLength, Func<T> loader)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(loader);

        lock (_gate)
        {
            if (_map.TryGetValue(key, out var node)
                && node.Value.StampTicks == stampTicks
                && node.Value.StampLength == stampLength)
            {
                if (!ReferenceEquals(node, _lru.First))
                {
                    _lru.Remove(node);
                    _lru.AddFirst(node);
                }
                return node.Value.Value;
            }
        }

        T loaded = loader();

        lock (_gate)
        {
            if (_map.TryGetValue(key, out var existing))
            {
                if (existing.Value.StampTicks == stampTicks
                    && existing.Value.StampLength == stampLength)
                {
                    if (!ReferenceEquals(existing, _lru.First))
                    {
                        _lru.Remove(existing);
                        _lru.AddFirst(existing);
                    }
                    return existing.Value.Value;
                }

                existing.Value = new CacheEntry(key, stampTicks, stampLength, loaded);
                if (!ReferenceEquals(existing, _lru.First))
                {
                    _lru.Remove(existing);
                    _lru.AddFirst(existing);
                }
                return loaded;
            }

            while (_map.Count >= _maxEntries && _lru.Last is { } victim)
            {
                _lru.RemoveLast();
                _map.Remove(victim.Value.Key);
            }

            var newNode = new LinkedListNode<CacheEntry>(
                new CacheEntry(key, stampTicks, stampLength, loaded));
            _lru.AddFirst(newNode);
            _map[key] = newNode;
            return loaded;
        }
    }

    public bool Remove(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return false;

        lock (_gate)
        {
            if (!_map.Remove(key, out var node))
                return false;
            _lru.Remove(node);
            return true;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _map.Clear();
            _lru.Clear();
        }
    }
}
