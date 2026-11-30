using Mono.Cecil;

namespace Tqc.Dotnet.ProgramMembers;

/// <summary>What the metadata says about a type, kept in the cache of the module.</summary>
internal readonly record struct TypeTraits(bool IsAbstract, bool IsFinal);

/// <summary>What the metadata says about a method, kept in the cache of the module.</summary>
internal readonly record struct MethodTraits(bool IsAbstract, bool IsVirtual);

internal static class DotnetMetadata
{
    /// <summary>The definition of a type; null if its assembly cannot be loaded.</summary>
    public static TypeDefinition? Definition(TypeReference reference)
    {
        try { return reference.Resolve(); }
        catch (AssemblyResolutionException) { return null; }
    }
}
