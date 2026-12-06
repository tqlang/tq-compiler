namespace Tq.Std.Memory;

/// <summary>
/// `Std.Memory.Allocator`: where objects are created. It is special: the compiler manages its calls.
/// `allocator.create(T)` creates a `T` on the heap and does not run a constructor; `allocator.create(T)(...)` runs the constructor of `T`
/// (a `newobj`, the only way to call one). Both give a `*T`. They are not members of the interface: nothing here is called.
/// </summary>
[TqProtocol]
public interface Allocator
{
}

/// <summary>The allocator of the garbage collector.</summary>
[TqStruct]
public struct GcAllocator : Allocator
{
}
