namespace ClaudeCodeAccountRotation.App.Observability;

internal sealed class RingBuffer<T>(int capacity)
{
    private readonly T[] _items = new T[capacity];
    private int _head;

    public int Capacity => _items.Length;

    public int Count { get; private set; }

    public long TotalAdded { get; private set; }

    public void Add(T item)
    {
        _items[_head] = item;
        _head = (_head + 1) % _items.Length;
        Count = Math.Min(Count + 1, _items.Length);
        TotalAdded++;
    }

    public IEnumerable<T> NewestFirst()
    {
        for (int index = 0; index < Count; index++)
        {
            yield return _items[(_head - 1 - index + _items.Length) % _items.Length];
        }
    }

    public IReadOnlyList<T> Newest(int? limit = null, Func<T, bool>? match = null)
    {
        IEnumerable<T> matching = match is null ? NewestFirst() : NewestFirst().Where(match);
        return [.. matching.Take(limit is > 0 ? limit.Value : Count)];
    }
}
