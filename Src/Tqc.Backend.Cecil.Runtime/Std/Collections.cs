using System.Collections.Generic;
using Tq.Builtin;

namespace Tq.Std;

/// <summary>`Std.Collections`.</summary>
[TqNamespace("Collections")]
public static class CollectionsStd
{
    /// <summary>A list that grows.</summary>
    [TqStruct]
    public struct DynamicArray<T>()
    {
        private readonly List<T> _list = new();

        [TqField("len")] public int Length => _list.Count;

        [TqField]
        public T this[int index]
        {
            get => _list[index];
            set => _list[index] = value;
        }

        [TqFunction("append")] public void Append(T value) => _list.Add(value);

        [TqFunction("appendMany")]
        public void AppendMany(Slice<T> values)
        {
            foreach (var value in values.Span) _list.Add(value);
        }

        [TqFunction("removeAt")] public void RemoveAt(int index) => _list.RemoveAt(index);
    }

    /// <summary>Values by key.</summary>
    [TqStruct]
    public struct Dictionary<TKey, TValue>() where TKey : notnull
    {
        private readonly System.Collections.Generic.Dictionary<TKey, TValue> _dict = new();

        [TqField]
        public TValue this[TKey key]
        {
            get => _dict[key];
            set => _dict[key] = value;
        }

        [TqField("len")] public int Length => _dict.Count;

        [TqFunction("hasKey")] public bool HasKey(TKey key) => _dict.ContainsKey(key);
        [TqFunction("put")] public void Put(TKey key, TValue value) => _dict.Add(key, value);

        /// <summary>Takes the key out and gives the value it had, or nothing (`?TValue`) if it was not there.</summary>
        [TqFunction("remove")]
        [return: System.Diagnostics.CodeAnalysis.MaybeNull]
        public TValue Remove(TKey key) => _dict.Remove(key, out var value) ? value : default;

        [TqFunction("clear")] public void Clear() => _dict.Clear();
    }
}
