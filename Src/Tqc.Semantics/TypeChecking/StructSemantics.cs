using Tqc.Dotnet.ProgramMembers;
using Tqc.IR.ProgramMembers;
using Tqc.IR.ProgramMembers.Primitive;
using Tqc.IR.ProgramMembers.Tq;
using Tqc.IR.References;

namespace Tqc.Semantics;

/// <summary>Whether a struct is handled by value or by reference.</summary>
internal static class StructSemantics
{
    /// <summary>
    /// By reference where it is written: what says so itself (.NET classes, structs of Tq marked `@refonly`) and whatever extends one
    /// of those. Everything else is written as a value, also when it extends another struct, and so are the errors, like `string`.
    /// </summary>
    public static bool IsReference(IStruct structure) => !IsError(structure) && IsReference(structure, []);

    /// <summary>A value of the struct is the reference to an object: a class, or an `error`, which is written as a value.</summary>
    public static bool IsHandle(IStruct structure) => IsReference(structure, []);

    /// <summary>`error`, or a struct that extends it.</summary>
    public static bool IsError(IStruct structure)
    {
        HashSet<object> visited = [];
        var current = structure is GenericInstance instance ? instance.Definition : structure;
        for (var container = current as IMemberContainer; container != null && visited.Add(container); container = container.Base)
            if (ReferenceEquals(container, CompilerStd.Types.Error)) return true;

        return false;
    }

    private static bool IsReference(IStruct structure, HashSet<IStruct> visited)
    {
        if (!visited.Add(structure)) return false;

        return structure switch
        {
            GenericInstance instance => IsReference(instance.Definition, visited),
            IObjectType type => type.IsReference || (type.Base is IStruct baseStruct && IsReference(baseStruct, visited)),
            _ => false,
        };
    }

    /// <summary>The type of a value of the struct: a reference when the struct is one.</summary>
    public static ITypeRef TypeOf(IStruct structure)
    {
        var type = new StructTypeReference(structure);
        return IsReference(structure) ? CompilerStd.Types.RefOf(type) : type;
    }

    /// <summary>The type of a value whose type is written as `written`: a struct that is by reference is `Ref(it)`.</summary>
    public static ITypeRef ValueTypeOf(ITypeRef written) =>
        written is StructTypeReference { Struct: var structure } ? TypeOf(structure) : written;
}
