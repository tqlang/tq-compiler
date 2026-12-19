using System;

namespace Tq;

/// <summary>
/// The base of every attribute of this assembly that is only read by the Tq compiler. A type that has `TqErase`
/// is not part of the final assembly, and neither is any type that derives from it, so the attributes are not either.
/// </summary>
[TqErase]
[AttributeUsage(AttributeTargets.All, AllowMultiple = true, Inherited = false)]
public abstract class TqMetaAttribute : Attribute;

/// <summary>
/// Marks a type that exists only so that the C# source reads naturally and the compiler of C# accepts it. The preprocessor
/// removes it from the final assembly, together with the types derived from it; what is left that uses it
/// (see <see cref="TqLoweringAttribute"/>) is rewritten, and if anything is not, that is an error of the build.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Interface | AttributeTargets.Enum | AttributeTargets.Delegate)]
public sealed class TqEraseAttribute(Type? replacement = null) : TqMetaAttribute
{
    /// <summary>The type that takes the place of the erased one where it is used (`throw new`, for instance), if there is one.</summary>
    public Type? Replacement => replacement;
}

/// <summary>What the compiler needs of the runtime, and finds by what the member is for, not by its name.</summary>
[TqErase]
public enum TqRoleKind
{
    /// <summary>`!void`: a struct with the error.</summary>
    Failable,
    /// <summary>`!T`: a generic struct with the value and the error.</summary>
    FailableOf,
    /// <summary>`error`: the abstract class every error extends.</summary>
    Error,
    /// <summary>`[]T`.</summary>
    Slice,
    /// <summary>`start..end:step`.</summary>
    Range,
    /// <summary>The class that has the helpers of the operators with no instruction; the compiler adds them.</summary>
    Ops,
    /// <summary>The class that gives the text of the values of an interpolated string.</summary>
    Formatter,
    /// <summary>`Format(object)` of the formatter.</summary>
    FormatObject,
    /// <summary>`Format(bool)` of the formatter.</summary>
    FormatBool,
    /// <summary>`Format(bool?)` of the formatter.</summary>
    FormatNullableBool,
    /// <summary>`Format&lt;T&gt;(T[])` of the formatter.</summary>
    FormatArray,
    /// <summary>`FormatValue&lt;T&gt;(T)` of the formatter.</summary>
    FormatValue,
    /// <summary>`Format(Formattable)` of the formatter: what writes a value of a type that implements `Formattable`.</summary>
    FormatFormattable,
    /// <summary>`FormatValue&lt;T&gt;(T, FormatSpec)` of the formatter: a value with the format that was written in the interpolation.</summary>
    FormatValueSpec,
    /// <summary>`Format&lt;T&gt;(T[], FormatSpec)` of the formatter.</summary>
    FormatArraySpec,
    /// <summary>The element of memory whose length is known, by reference: `ref T At&lt;T&gt;(T*, int, int)`.</summary>
    ElementAt,
    /// <summary>`DisposeElements&lt;T&gt;(T[], ulong[])`: destroys the elements of an array that have a value.</summary>
    DisposeElements,
    /// <summary>`DisposeBlock&lt;T&gt;(T*, int, ulong[])`: the same for a block of the stack.</summary>
    DisposeBlock,
}

/// <summary>What the member is for. See <see cref="TqRoleKind"/>.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Method)]
public sealed class TqRoleAttribute(TqRoleKind role) : TqMetaAttribute
{
    public TqRoleKind Role => role;
}

/// <summary>The operations that the preprocessor knows how to put in place of a call to a member of an erased type.</summary>
[TqErase]
public enum TqLoweringKind
{
    /// <summary>
    /// The generic type: `Ref&lt;T&gt;` is `*T`. Where it is used it becomes `T` if `T` is a reference type (a class or an interface), and a
    /// reference to a `T` (`T&amp;`) if it is a value.
    /// </summary>
    ReferenceType,
    /// <summary>The member that reads what a reference refers to (`Ref&lt;T&gt;.Derref`): the reference is already what it gives.</summary>
    Dereference,
    /// <summary>The method that makes a reference of its argument (`AsRef`): the argument is already one.</summary>
    Reference,
}

/// <summary>How a call to a member of an erased type is rewritten. See <see cref="TqLoweringKind"/>.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Method | AttributeTargets.Property)]
public sealed class TqLoweringAttribute(TqLoweringKind kind) : TqMetaAttribute
{
    public TqLoweringKind Kind => kind;
}

/// <summary>What happens when two members of the same name come together in a namespace (`@linkage(Linkage.weak)` in Tq).</summary>
[TqTypedef]
public enum Linkage
{
    /// <summary>The member is the one. Two strong members of the same name are an error. This is the default.</summary>
    strong,
    /// <summary>The member is a default that a strong one of the same name replaces. Two weak members of the same name are an error.</summary>
    weak,
}

/// <summary>How the member links with others of the same name. Strong, if the attribute is not there.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Interface | AttributeTargets.Enum
                | AttributeTargets.Method | AttributeTargets.Property | AttributeTargets.Field)]
public sealed class TqLinkageAttribute(Linkage linkage = Linkage.strong) : TqMetaAttribute
{
    public Linkage Linkage => linkage;
}
