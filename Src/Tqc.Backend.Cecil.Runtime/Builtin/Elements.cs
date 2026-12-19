using System;

namespace Tq.Builtin;

/// <summary>
/// What destroys the elements of an array declared with `∅` where it goes out of scope: only those that were given a value, which are the
/// ones that have their bit set (one bit per element, as the compiler keeps them). Only called for elements that have a destructor.
/// </summary>
public static unsafe class Elements
{
    /// <summary>The elements of an array of the heap that have a value.</summary>
    [TqRole(TqRoleKind.DisposeElements)]
    public static void DisposeElements<T>(T[] array, ulong[] given) where T : IDisposable
    {
        for (var index = array.Length - 1; index >= 0; index--)
        {
            if (((given[index >> 6] >> (index & 63)) & 1) == 0) continue;
            array[index]?.Dispose();
        }
    }

    /// <summary>The elements of a block of the stack that have a value.</summary>
    [TqRole(TqRoleKind.DisposeBlock)]
    public static void DisposeBlock<T>(T* block, int length, ulong[] given) where T : unmanaged, IDisposable
    {
        for (var index = length - 1; index >= 0; index--)
        {
            if (((given[index >> 6] >> (index & 63)) & 1) == 0) continue;
            block[index].Dispose();
        }
    }
}
