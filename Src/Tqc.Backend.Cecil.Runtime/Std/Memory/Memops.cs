using System;
using System.Runtime.CompilerServices;
using Tq.Builtin;

namespace Tq.Std.Memory;

/// <summary>`Std.Memory`: heap allocation and the operations over slices. `Unsafe` is in <c>Unsafe.cs</c>.</summary>
[TqNamespace]
public static partial class Memops
{
    [TqFunction] public static void copy<T>(Slice<T> source, Slice<T> target)
    {
        if (source.Length != target.Length) return;
        source.Span.CopyTo(target.Span);
    }
    [TqFunction] public static bool compare<T>(Slice<T> a, Slice<T> b)
    {
        if (a.Length != b.Length) return false;
        var left = a.Span;
        var right = b.Span;
        var comparer = System.Collections.Generic.EqualityComparer<T>.Default;
        for (var i = 0; i < left.Length; i++)
            if (!comparer.Equals(left[i], right[i])) return false;
        return true;
    }
    [TqFunction] public static void fill<T>(Slice<T> slice, T value) => slice.Span.Fill(value);

}
