using System.Runtime.CompilerServices;

namespace Tq.Std.Type;

[TqNamespace]
public static class TypeInfo
{
    /// <summary>The size of `T` in bytes.</summary>
    [TqFunction, MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint sizeOf<T>() => (uint)Unsafe.SizeOf<T>();

    /// <summary>The size of `T` in bits.</summary>
    [TqFunction, MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint bitSizeOf<T>() => (uint)Unsafe.SizeOf<T>() * 8;
}
