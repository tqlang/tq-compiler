using System;

namespace Tq;

/// <summary>
/// Indicates that the class represents a tq namespace (static class only)
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public class TqNamespaceAttribute(string? name = null) : TqMetaAttribute
{
    public string? Name => name;
}

/// <summary>
/// Indicates that the structure represents a tq struct
/// </summary>
[AttributeUsage(AttributeTargets.Struct | AttributeTargets.Class)]
public class TqStructAttribute : TqMetaAttribute
{
    public readonly string? Name;
    public readonly Type? Extends;

    public TqStructAttribute() {}
    
    public TqStructAttribute(string name) => Name = name;
    public TqStructAttribute(string name, Type extends)
    {
        Name    = name;
        Extends = extends;
    }
    public TqStructAttribute(Type extends)
    {
        Extends = extends;
    }
}

/// <summary>
/// Indicates that the enum or class represents a tq typedef
/// </summary>
[AttributeUsage(AttributeTargets.Enum | AttributeTargets.Class)]
public class TqTypedefAttribute(string? name = null) : TqMetaAttribute
{
    public string? Name => name;
}

/// <summary>
/// Indicates that the interface represents a tq protocol
/// </summary>
[AttributeUsage(AttributeTargets.Interface)]
public class TqProtocolAttribute(string? name = null) : TqMetaAttribute
{
    public string? Name => name;
}

/// <summary>
/// Indicates that the field or property represents a tq field or property
/// </summary>
[AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
public class TqFieldAttribute(string? name = null) : TqMetaAttribute
{
    public string? Name => name;
}

/// <summary>
/// Indicates that the method represents a tq function
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public class TqFunctionAttribute(string? name = null) : TqMetaAttribute
{
    public string? Name => name;
}


/// <summary>
/// The extension method is how `value[begin..end]` takes a part of the value whose type hosts it (the string: see `Tq.Std.Types.String`).
/// Which one is called depends on the signature: a method of two `int` (`begin`, `end`) is used for any range that is written between the
/// brackets, and a method of a `Range&lt;T&gt;` only for a range that is a value, which cannot be checked while compiling.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class TqSliceOverloadAttribute : TqMetaAttribute;

/// <summary>The extension method is what `value.name` is, written without parentheses, for the type that hosts it (`text.len`).</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class TqGetterAttribute : TqMetaAttribute;

/// <summary>The extension method is what `value[index]` is, for the type that hosts it (`text[3]`): the element at the position.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class TqIndexerAttribute : TqMetaAttribute;

/// <summary>
/// The size of an integer of the signature of a .NET member. `int` and `uint` of C# are the `int` and `uint` of Tq (the natural size),
/// and with this attribute they are the `i32` and `u32` (the same size, but another type, which converts with `as`).
/// </summary>
[AttributeUsage(AttributeTargets.Parameter | AttributeTargets.ReturnValue | AttributeTargets.Field | AttributeTargets.Property)]
public sealed class TqTypeAttribute(TqTypeKind kind) : TqMetaAttribute
{
    public TqTypeKind Kind => kind;
}

/// <summary>What a `System.Int32` or `System.UInt32` is in Tq, when it is not the natural one: where it is a `ref`, an array or a nullable, too.</summary>
public enum TqTypeKind
{
    /// <summary>`i32`: a `System.Int32`.</summary>
    I32 = 0,

    /// <summary>`u32`: a `System.UInt32`.</summary>
    U32 = 1,
}
