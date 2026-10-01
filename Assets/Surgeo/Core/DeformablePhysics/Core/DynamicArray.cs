using System;
using System.Collections.Generic;

namespace Surgeo.Core
{
    /// <summary>
    /// Growable array with direct access to the backing store (so Burst jobs and native copies can read
    /// Items[0..Count) without allocations). Removal is swap with last, so indices are not stable across removes.
    /// </summary>
    [Serializable]
    public sealed class DynamicArray<T>
    {
        public T[] Items;
        public int Count;
        /// <summary>Incremented on every structural change (add/remove). Consumers use it to know when to re sync native copies.</summary>
        public int Version;

        public DynamicArray(int capacity = 16)
        {
            Items = new T[Math.Max(1, capacity)];
            Count = 0;
        }

        public DynamicArray(T[] source)
        {
            Items = source == null || source.Length == 0 ? new T[1] : (T[])source.Clone();
            Count = source?.Length ?? 0;
        }

        public ref T this[int i] => ref Items[i];

        public int Capacity => Items.Length;

        public void EnsureCapacity(int min)
        {
            if (Items.Length >= min) return;
            int n = Items.Length;
            while (n < min) n *= 2;
            Array.Resize(ref Items, n);
        }

        public int Add(T item)
        {
            if (Count == Items.Length) Array.Resize(ref Items, Items.Length * 2);
            Items[Count] = item;
            Version++;
            return Count++;
        }

        public void AddRange(T[] items, int count = -1)
        {
            int n = count < 0 ? items.Length : count;
            EnsureCapacity(Count + n);
            Array.Copy(items, 0, Items, Count, n);
            Count += n;
            Version++;
        }

        public void RemoveAtSwapBack(int index)
        {
            Count--;
            if (index != Count) Items[index] = Items[Count];
            Items[Count] = default;
            Version++;
        }

        /// <summary>Removes every item for which predicate returns true. Keeps order.</summary>
        public int RemoveAll(Predicate<T> predicate)
        {
            int w = 0;
            for (int r = 0; r < Count; r++)
            {
                if (!predicate(Items[r])) Items[w++] = Items[r];
            }
            int removed = Count - w;
            for (int i = w; i < Count; i++) Items[i] = default;
            Count = w;
            if (removed > 0) Version++;
            return removed;
        }

        public void Clear()
        {
            Array.Clear(Items, 0, Count);
            Count = 0;
            Version++;
        }

        public T[] ToArray()
        {
            var a = new T[Count];
            Array.Copy(Items, a, Count);
            return a;
        }

        public Span<T> AsSpan() => new Span<T>(Items, 0, Count);
    }
}
