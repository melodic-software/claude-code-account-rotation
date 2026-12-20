namespace ClaudeCodeAccountRotation.App.Security;

/// <summary>
/// Bounded in-memory replay-nonce cache for authenticated peer requests.
/// Expired nonces are evicted before each insert; when full after eviction,
/// new entries are refused fail-closed.
/// </summary>
internal sealed class PeerNonceReplayCache
{
    public const int DefaultMaxEntries = 10_000;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, DateTimeOffset> _seen = new(StringComparer.Ordinal);
    private readonly Queue<(string Key, DateTimeOffset ExpiresAt)> _expiryOrder = new();
    private readonly int _maxEntries;

    public PeerNonceReplayCache(int maxEntries = DefaultMaxEntries)
    {
        if (maxEntries < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEntries), maxEntries, "Maximum replay cache size must be positive.");
        }

        _maxEntries = maxEntries;
    }

    public bool TryRecord(string keyId, string nonce, DateTimeOffset now, TimeSpan ttl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyId);
        ArgumentException.ThrowIfNullOrWhiteSpace(nonce);
        string composite = keyId + ":" + nonce;
        DateTimeOffset expiresAt = now + ttl;

        lock (_gate)
        {
            EvictExpired(now);
            if (_seen.ContainsKey(composite) || _seen.Count >= _maxEntries)
            {
                return false;
            }

            _seen.Add(composite, expiresAt);
            _expiryOrder.Enqueue((composite, expiresAt));
            return true;
        }
    }

    private void EvictExpired(DateTimeOffset now)
    {
        while (_expiryOrder.Count > 0 && _expiryOrder.Peek().ExpiresAt <= now)
        {
            (string key, DateTimeOffset expiresAt) = _expiryOrder.Dequeue();
            if (_seen.TryGetValue(key, out DateTimeOffset recorded) && recorded == expiresAt)
            {
                _seen.Remove(key);
            }
        }
    }
}
