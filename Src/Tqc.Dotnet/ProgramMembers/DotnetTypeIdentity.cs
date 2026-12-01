using Mono.Cecil;

namespace Tqc.Dotnet.ProgramMembers;

/// <summary>
/// When two types of .NET are the same one for Tq. A module of its own makes a type of its own for what its assemblies refer to and
/// do not have (`System.Object` for a library that is not the framework), and that is not another type than the `Object` of the
/// module of the framework: they are the same when they are of the same kind and have the same full name.
/// </summary>
internal static class DotnetTypeIdentity
{
    public static bool Same(IDotnetType self, object? other) =>
        ReferenceEquals(self, other)
        || (other is IDotnetType type && other.GetType() == self.GetType() && Name(type.TypeReference) == Name(self.TypeReference));

    public static int Hash(IDotnetType self) => HashCode.Combine(self.GetType(), Name(self.TypeReference));

    private static string Name(TypeReference reference) => reference.FullName;
}
