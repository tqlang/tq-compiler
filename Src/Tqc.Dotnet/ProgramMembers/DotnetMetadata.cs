using Mono.Cecil;

namespace Tqc.Dotnet.ProgramMembers;

/// <summary>What the metadata says about a type, kept in the cache of the module.</summary>
internal readonly record struct TypeTraits(bool IsAbstract, bool IsFinal);

/// <summary>What the metadata says about a method, kept in the cache of the module.</summary>
internal readonly record struct MethodTraits(bool IsAbstract, bool IsVirtual, bool IsReadOnly);

internal static class DotnetMetadata
{
    private const string ReadOnlyAttribute = "System.Runtime.CompilerServices.IsReadOnlyAttribute";

    /// <summary>`readonly` member of a struct, or an instance member (not a constructor) of a `readonly struct`.</summary>
    public static bool IsReadOnly(MethodDefinition method) =>
        method.HasThis && !method.IsConstructor
        && (method.CustomAttributes.Any(attribute => attribute.AttributeType.FullName == ReadOnlyAttribute)
            || method.DeclaringType is { IsValueType: true } type && type.CustomAttributes.Any(attribute => attribute.AttributeType.FullName == ReadOnlyAttribute));

    /// <summary>The definition of a type; null if its assembly cannot be loaded.</summary>
    public static TypeDefinition? Definition(TypeReference reference)
    {
        try { return reference.Resolve(); }
        catch (AssemblyResolutionException) { return null; }
    }
}
