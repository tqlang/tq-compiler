using System.Collections.Generic;

namespace Tq.Std.Collections;

[TqStruct]
public readonly struct Dictionary<TKey, TValue>(): IEnumerable<KeyValuePair<TKey, TValue>> where TKey : notnull
{
    private readonly System.Collections.Generic.Dictionary<TKey, TValue> _dict = new();

    [TqField] public TValue this[TKey key]
    {
        get => _dict[key];
        set => _dict[key] = value;
    }

    [TqField] public int len => _dict.Count;

    [TqFunction] public bool hasKey(TKey key) => _dict.ContainsKey(key);
    [TqFunction] public bool hasKey(TKey key, out TValue? value) => _dict.TryGetValue(key, out value);
    [TqFunction] public void put(TKey key, TValue value) => _dict.Add(key, value);
    
    [TqFunction] public bool remove(TKey key, [TqReturnValue] out TValue value) => _dict.Remove(key, out value!);

    [TqFunction] public void clear() => _dict.Clear();

    public IEnumerator<KeyValuePair<TKey, TValue>> GetEnumerator() => _dict.GetEnumerator();
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => _dict.GetEnumerator();
    
}
