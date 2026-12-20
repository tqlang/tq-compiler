namespace Tq.Std.Collections;

[TqStruct]
public struct HashSet<T>() where T : notnull
{
    private readonly System.Collections.Generic.HashSet<T> _set = [];
    
    [TqField] public int len => _set.Count;

    [TqFunction] public bool hasKey(T key) => _set.Contains(key);
    [TqFunction] public void put(T value) => _set.Add(value);
    
    [TqFunction] public bool remove(T value) => _set.Remove(value);

    [TqFunction] public void clear() => _set.Clear();
}
