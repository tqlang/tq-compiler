using System.Runtime.CompilerServices;

namespace Tq.Std.Type;

/// <summary>`Std.Type`: what is asked about a type. The runtime answers for the type of the program, wherever it runs.</summary>
[TqNamespace]
public static class TypeFunctions
{
    /// <summary>The size of `T` in bytes.</summary>
    [TqFunction, MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint sizeOf<T>() => (uint)Unsafe.SizeOf<T>();

    /// <summary>The size of `T` in bits.</summary>
    [TqFunction, MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint bitSizeOf<T>() => (uint)Unsafe.SizeOf<T>() * 8;
}
