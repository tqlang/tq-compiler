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

/// <summary>
/// On a method of a protocol that returns the protocol itself (`TextWriter write(string)`): in Tq it returns the type it is called on,
/// as a reference (`sb.write("a")` is a `*StringBuilder`, so what is written next is still a method of the `StringBuilder`). The method
/// of C# keeps returning the protocol, because that is what the interface says; the compiler gives the reference that the call was
/// made on in place of what it returns.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public class TqReturnsSelfAttribute : TqMetaAttribute;
