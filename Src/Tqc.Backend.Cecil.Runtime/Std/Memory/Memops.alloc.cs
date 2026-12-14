using System;
using Tq.Builtin;

namespace Tq.Std.Memory;

public static partial class Memops
{
    /// <summary>Allocates a slice in heap memory.</summary>
    [TqFunction] public static Slice<T> alloc<T>(int length, nuint alignment) => alloc<T>(unchecked((nuint)length), alignment);
    [TqFunction] public static Slice<T> alloc<T>(nuint length, nuint alignment) => new(GC.AllocateArray<T>(checked((int)length)));
    [TqFunction] public static void free(object? value) {}
    
}
