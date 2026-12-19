using System;

namespace Tq;

/// <summary>
/// Forces the TQ compiler to inline the function contents
/// instead of delegating it to dotnet. The method is then
/// removed from the final namespace.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public class TqInlineAttribute() : TqMetaAttribute;


/// <summary>
/// Indicates if a `out` parameter represents the return value
/// of the function.
/// </summary>
[AttributeUsage(AttributeTargets.Parameter)]
public class TqReturnValueAttribute() : TqMetaAttribute;
