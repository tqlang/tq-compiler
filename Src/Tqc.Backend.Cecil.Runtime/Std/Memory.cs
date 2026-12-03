using System;
using System.Runtime.CompilerServices;
using Tq.Builtin;

namespace Tq.Std;

/// <summary>`Std.Memory`: heap allocation and the operations over slices. `Unsafe` is in <c>Unsafe.cs</c>.</summary>
[TqNamespace("Memory")]
public static partial class MemoryStd
{
    /// <summary>Allocates a slice in heap memory.</summary>
    [TqFunction("alloc")]
    public static Slice<T> Alloc<T>(nuint length, nuint alignment) => new(GC.AllocateArray<T>(checked((int)length)));

    /// <summary>Copies `source` over `target` (nothing if they do not have the same length).</summary>
    [TqFunction("copy")]
    public static void Copy<T>(Slice<T> source, Slice<T> target)
    {
        if (source.Length != target.Length) return;
        source.Span.CopyTo(target.Span);
    }

    /// <summary>Whether two slices have the same length and the same elements.</summary>
    [TqFunction("compare")]
    public static bool Compare<T>(Slice<T> a, Slice<T> b)
    {
        if (a.Length != b.Length) return false;
        var left = a.Span;
        var right = b.Span;
        var comparer = System.Collections.Generic.EqualityComparer<T>.Default;
        for (var i = 0; i < left.Length; i++)
            if (!comparer.Equals(left[i], right[i])) return false;
        return true;
    }

    [TqFunction("fill")]
    public static void Fill<T>(Slice<T> slice, T value) => slice.Span.Fill(value);

    [TqFunction("copy")] public static void Copy(Slice<sbyte> source, Slice<sbyte> target) => Copy<sbyte>(source, target);
    [TqFunction("compare")] public static bool Compare(Slice<sbyte> a, Slice<sbyte> b) => Compare<sbyte>(a, b);
    [TqFunction("fill")] public static void Fill(Slice<sbyte> slice, sbyte value) => Fill<sbyte>(slice, value);

    [TqFunction("copy")] public static void Copy(Slice<byte> source, Slice<byte> target) => Copy<byte>(source, target);
    [TqFunction("compare")] public static bool Compare(Slice<byte> a, Slice<byte> b) => Compare<byte>(a, b);
    [TqFunction("fill")] public static void Fill(Slice<byte> slice, byte value) => Fill<byte>(slice, value);

    [TqFunction("copy")] public static void Copy(Slice<short> source, Slice<short> target) => Copy<short>(source, target);
    [TqFunction("compare")] public static bool Compare(Slice<short> a, Slice<short> b) => Compare<short>(a, b);
    [TqFunction("fill")] public static void Fill(Slice<short> slice, short value) => Fill<short>(slice, value);

    [TqFunction("copy")] public static void Copy(Slice<ushort> source, Slice<ushort> target) => Copy<ushort>(source, target);
    [TqFunction("compare")] public static bool Compare(Slice<ushort> a, Slice<ushort> b) => Compare<ushort>(a, b);
    [TqFunction("fill")] public static void Fill(Slice<ushort> slice, ushort value) => Fill<ushort>(slice, value);

    [TqFunction("copy")] public static void Copy(Slice<int> source, Slice<int> target) => Copy<int>(source, target);
    [TqFunction("compare")] public static bool Compare(Slice<int> a, Slice<int> b) => Compare<int>(a, b);
    [TqFunction("fill")] public static void Fill(Slice<int> slice, int value) => Fill<int>(slice, value);

    [TqFunction("copy")] public static void Copy(Slice<uint> source, Slice<uint> target) => Copy<uint>(source, target);
    [TqFunction("compare")] public static bool Compare(Slice<uint> a, Slice<uint> b) => Compare<uint>(a, b);
    [TqFunction("fill")] public static void Fill(Slice<uint> slice, uint value) => Fill<uint>(slice, value);

    [TqFunction("copy")] public static void Copy(Slice<long> source, Slice<long> target) => Copy<long>(source, target);
    [TqFunction("compare")] public static bool Compare(Slice<long> a, Slice<long> b) => Compare<long>(a, b);
    [TqFunction("fill")] public static void Fill(Slice<long> slice, long value) => Fill<long>(slice, value);

    [TqFunction("copy")] public static void Copy(Slice<ulong> source, Slice<ulong> target) => Copy<ulong>(source, target);
    [TqFunction("compare")] public static bool Compare(Slice<ulong> a, Slice<ulong> b) => Compare<ulong>(a, b);
    [TqFunction("fill")] public static void Fill(Slice<ulong> slice, ulong value) => Fill<ulong>(slice, value);

    [TqFunction("copy")] public static void Copy(Slice<Int128> source, Slice<Int128> target) => Copy<Int128>(source, target);
    [TqFunction("compare")] public static bool Compare(Slice<Int128> a, Slice<Int128> b) => Compare<Int128>(a, b);
    [TqFunction("fill")] public static void Fill(Slice<Int128> slice, Int128 value) => Fill<Int128>(slice, value);

    [TqFunction("copy")] public static void Copy(Slice<UInt128> source, Slice<UInt128> target) => Copy<UInt128>(source, target);
    [TqFunction("compare")] public static bool Compare(Slice<UInt128> a, Slice<UInt128> b) => Compare<UInt128>(a, b);
    [TqFunction("fill")] public static void Fill(Slice<UInt128> slice, UInt128 value) => Fill<UInt128>(slice, value);

    [TqFunction("copy")] public static void Copy(Slice<bool> source, Slice<bool> target) => Copy<bool>(source, target);
    [TqFunction("compare")] public static bool Compare(Slice<bool> a, Slice<bool> b) => Compare<bool>(a, b);
    [TqFunction("fill")] public static void Fill(Slice<bool> slice, bool value) => Fill<bool>(slice, value);
}
