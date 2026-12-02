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
[AttributeUsage(AttributeTargets.Struct)]
public class TqStructAttribute : TqMetaAttribute
{
    public readonly string? Name;
    public readonly Type? Extends;
    public readonly Type[] Implements = [];

    public TqStructAttribute() {}
    
    public TqStructAttribute(string name) => Name = name;
    public TqStructAttribute(string name, Type extends, params Type[] implements)
    {
        Name = name;
        Extends = extends;
        Implements = implements;
    }
    
    public TqStructAttribute(Type extends, params Type[] implements)
    {
        Extends    = extends;
        Implements = implements;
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
