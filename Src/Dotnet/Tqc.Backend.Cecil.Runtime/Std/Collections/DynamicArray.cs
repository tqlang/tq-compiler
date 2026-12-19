using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Tq.Builtin;

namespace Tq.Std.Collections;

[TqStruct]
public readonly struct DynamicArray<T>()
{
    private readonly List<T> _list = [];

    [TqField] public int len => _list.Count;
    [TqField] public Slice<T> items => RuntimeHelpers.IsReferenceOrContainsReferences<T>()
        ? GetListItems(_list).AsMemory()
        : CollectionsMarshal.AsSpan(_list);

    [TqField] public T this[int index]
    {
        get => _list[index];
        set => _list[index] = value;
    }

    [TqFunction] public void append(T value) => _list.Add(value);

    [TqFunction] public void appendMany(Slice<T> values)
    {
        foreach (var value in values.Span) _list.Add(value);
    }

    [TqFunction] public void removeAt(int index) => _list.RemoveAt(index);

    [TqFunction] public Slice<T> toOwnedArray()
    {
        if (this.len == 0) return Slice<T>.Empty;
        
        var destinationArray = new T[len];
        _list.CopyTo(destinationArray);
        _list.Clear();
        
        return destinationArray;
    }
    
    
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_items")]
    private static extern ref T[] GetListItems(List<T> list);
}
