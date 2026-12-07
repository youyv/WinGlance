namespace WinGlance.Core;

/// <summary>Bounded queue with O(1) head eviction and last-point replacement.</summary>
internal sealed class BoundedDeque<T>(int capacity)
{
    private T[] _items = new T[Math.Min(8, capacity)];
    private int _head;
    public int Count { get; private set; }
    public T this[Index index]
    {
        get => _items[(_head + index.GetOffset(Count)) % _items.Length];
        set => _items[(_head + index.GetOffset(Count)) % _items.Length] = value;
    }
    public void Add(T item)
    {
        if (Count == capacity) RemoveFirst();
        if (Count == _items.Length)
        {
            var grown = new T[Math.Min(capacity, _items.Length * 2)];
            for (int i = 0; i < Count; i++) grown[i] = this[i];
            _items = grown; _head = 0;
        }
        _items[(_head + Count) % _items.Length] = item;
        Count++;
    }
    public void RemoveFirst()
    {
        if (Count == 0) return;
        _items[_head] = default!;
        _head = (_head + 1) % _items.Length;
        Count--;
    }
    public T[] ToArray()
    {
        var result = new T[Count];
        for (int i = 0; i < Count; i++) result[i] = this[i];
        return result;
    }
}
