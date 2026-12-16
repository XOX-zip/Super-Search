namespace SuperSearch;

public sealed class CacheEntry
{
    public List<SearchResult> Results { get; init; } = new();
    public int Raw { get; init; }
    public bool AiUsed { get; init; }
    public bool AiFailed { get; init; }
    public bool AiConfigured { get; init; }
    public string? Notice { get; init; }
    public string? DebugPath { get; init; }
    public string RankEngine { get; init; } = "dotnet";
    public DateTime Stored { get; init; } = DateTime.UtcNow;
}

public sealed class SearchCache
{
    const int Capacity = 48;

    readonly object _gate = new();
    readonly Dictionary<string, CacheEntry> _map = new(StringComparer.Ordinal);
    readonly LinkedList<string> _lru = new();
    readonly Dictionary<string, LinkedListNode<string>> _nodes = new(StringComparer.Ordinal);

    public static string Key(string query, SearchOptions options, int pages, string ai)
    {
        return string.Join('|',
            query.ToLowerInvariant(),
            options.Limit,
            options.Site ?? "",
            options.NoAi ? "1" : "0",
            options.FilterJunk ? "1" : "0",
            options.Dedupe ? "1" : "0",
            pages,
            ai);
    }

    public bool TryGet(string key, int ttlSeconds, out CacheEntry entry)
    {
        entry = null!;
        if (ttlSeconds <= 0) return false;

        lock (_gate)
        {
            if (!_map.TryGetValue(key, out var found)) return false;

            if ((DateTime.UtcNow - found.Stored).TotalSeconds > ttlSeconds)
            {
                Remove(key);
                return false;
            }

            if (_nodes.TryGetValue(key, out var node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
            }

            entry = found;
            return true;
        }
    }

    public void Set(string key, CacheEntry entry)
    {
        lock (_gate)
        {
            if (_map.ContainsKey(key)) Remove(key);

            _map[key] = entry;
            var node = _lru.AddFirst(key);
            _nodes[key] = node;

            while (_map.Count > Capacity && _lru.Last is { } last)
                Remove(last.Value);
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _map.Clear();
            _lru.Clear();
            _nodes.Clear();
        }
    }

    void Remove(string key)
    {
        _map.Remove(key);
        if (_nodes.Remove(key, out var node)) _lru.Remove(node);
    }
}
