using System;

namespace Tq;

/// <summary>
/// Indicates that the tq struct is abstract
/// </summary>
[AttributeUsage(AttributeTargets.Struct)]
public class TqAbstractAttribute(string? name = null) : Attribute;

/// <summary>
/// Indicates that the tq struct's method is virtual
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Property)]
public class TqVirtualAttribute(string? name = null) : Attribute;

/// <summary>
/// Indicates that the tq struct's method is overriden
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Property)]
public class TqOverride(Type? fromWho = null) : Attribute;
