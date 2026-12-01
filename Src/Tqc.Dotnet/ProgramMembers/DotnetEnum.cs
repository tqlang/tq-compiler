using System.Collections.Immutable;
using Mono.Cecil;
using Tqc.IR.ProgramMembers;
using Tqc.IR.References;

namespace Tqc.Dotnet.ProgramMembers;

public class DotnetEnum(TypeReference typeRef, string name) : IStruct, IDotnetType, IObjectType
{
    public TypeReference TypeReference => typeRef;
    public string Name => name;

    // What the metadata says; a type whose assembly cannot be loaded is taken as having no restrictions.
    /// <summary>What the metadata says about it, when it was read from the cache of the module (so the assembly is not opened to ask).</summary>
    internal TypeTraits? Traits { get; set; }

    public bool IsAbstract => Traits?.IsAbstract ?? DotnetMetadata.Definition(typeRef) is { IsAbstract: true };
    public bool IsInterface => false;
    public bool IsFinal => Traits?.IsFinal ?? DotnetMetadata.Definition(typeRef) is { IsSealed: true };
    public bool IsReference => false;

    /// <summary>Set once every type exists, so that members can point to any type.</summary>
    public ImmutableDictionary<string, IMember>? Members { get; set; }

    /// <summary>
    /// `System.Object`, only to find what every value has (`ToString`, `Equals`...). It is not `Base`: a struct of .NET
    /// is by value, whatever `ValueType` and `Object` are.
    /// </summary>
    public ITypeRef? ObjectType { get; set; }

    public IMember? TryGetMember(string memberName) => DotnetInheritance.Find(this, Members, memberName, DotnetInheritance.ObjectOf(ObjectType));
    public IEnumerable<IMember> OwnMembers => Members?.Values ?? [];
    
    public override bool Equals(object? obj) => DotnetTypeIdentity.Same(this, obj);
    public override int GetHashCode() => DotnetTypeIdentity.Hash(this);

    public override string ToString() => $"enum {name}";
}
