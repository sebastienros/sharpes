using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SharpES;

/// <summary>
/// Contiguous growable arena buffer mirroring Blood's Vec&lt;T&gt;.
/// Stored as a struct so hot arrays can be indexed by ref with zero List&lt;T&gt; indirection
/// and structs inside the buffer can be mutated in-place.
/// </summary>
public struct ArenaVec<T>
{
    public T[] Items;
    public int Count;

    public ArenaVec(int initialCapacity)
    {
        Items = initialCapacity > 0 ? new T[initialCapacity] : Array.Empty<T>();
        Count = 0;
    }

    public static ArenaVec<T> Filled(int count, T value = default!)
    {
        var arr = count > 0 ? new T[count] : Array.Empty<T>();
        if (!EqualityComparer<T>.Default.Equals(value, default!))
            Array.Fill(arr, value);
        return new ArenaVec<T> { Items = arr, Count = count };
    }

    public static ArenaVec<T> Empty => new() { Items = Array.Empty<T>(), Count = 0 };

    public readonly int Capacity => Items?.Length ?? 0;
    public readonly bool IsEmpty => Count == 0;

    public ref T this[int index]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => ref Items[index];
    }

    public ref T this[uint index]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => ref Items[(int)index];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Push(T item)
    {
        int n = Count;
        T[] arr = Items;
        if (arr is null || (uint)n >= (uint)arr.Length)
        {
            Grow(n + 1);
            arr = Items;
        }
        arr[n] = item;
        Count = n + 1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T Pop()
    {
        int n = Count - 1;
        Count = n;
        return Items[n];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Clear() => Count = 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Truncate(int newCount)
    {
        if (newCount < Count) Count = newCount;
    }

    public void Reserve(int additional)
    {
        int need = Count + additional;
        if (Items is null || need > Items.Length)
            Grow(need);
    }

    public void EnsureCapacity(int minCapacity)
    {
        if (Items is null || minCapacity > Items.Length)
            Grow(minCapacity);
    }

    public void Resize(int newCount, T fillValue = default!)
    {
        if (newCount > Count)
        {
            bool grew = Items is null || newCount > Items.Length;
            if (grew) Grow(newCount);
            if (!EqualityComparer<T>.Default.Equals(fillValue, default!))
                Array.Fill(Items, fillValue, Count, newCount - Count);
            else if (!grew)
                Array.Clear(Items, Count, newCount - Count);
        }
        Count = newCount;
    }

    public void PushRange(ReadOnlySpan<T> span)
    {
        if (span.IsEmpty) return;
        int n = Count;
        int need = n + span.Length;
        if (Items is null || need > Items.Length)
            Grow(need);
        span.CopyTo(Items.AsSpan(n, span.Length));
        Count = need;
    }

    public void CopyWithin(int dst, int src, int len)
    {
        if (len <= 0) return;
        int end = dst + len;
        if (Items is null || end > Items.Length)
            Grow(end);
        Array.Copy(Items, src, Items, dst, len);
        if (end > Count) Count = end;
    }

    public T SwapRemove(int index)
    {
        int last = Count - 1;
        T removed = Items[index];
        if (index != last)
            Items[index] = Items[last];
        Count = last;
        return removed;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly Span<T> AsSpan() => Items is null ? Span<T>.Empty : Items.AsSpan(0, Count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly Span<T> Slice(int start, int length) => Items.AsSpan(start, length);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly ReadOnlySpan<T> AsReadOnlySpan() => Items is null ? ReadOnlySpan<T>.Empty : new ReadOnlySpan<T>(Items, 0, Count);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Grow(int minCapacity)
    {
        int cur = Items?.Length ?? 0;
        int next = cur == 0 ? 8 : cur * 2;
        if ((uint)next > 0x7FFF_FFC7u) next = 0x7FFF_FFC7;
        if (next < minCapacity) next = minCapacity;
        var arr = new T[next];
        if (Count > 0 && Items is not null)
            Array.Copy(Items, arr, Count);
        Items = arr;
    }
}
