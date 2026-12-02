using System;

namespace Tq;

/// <summary>
/// Indicates that the tq struct is abstract
/// </summary>
[AttributeUsage(AttributeTargets.Struct)]
public class TqAbstractAttribute : TqMetaAttribute;

/// <summary>
/// Indicates that the tq struct's method is virtual
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Property)]
public class TqVirtualAttribute : TqMetaAttribute;

/// <summary>
/// Indicates that the tq struct's method is overriden. `fromWho` is the struct (or protocol) the
/// function comes from, when the same name is in more than one.
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Property)]
public class TqOverrideAttribute(Type? fromWho = null) : TqMetaAttribute
{
    public Type? FromWho => fromWho;
}
