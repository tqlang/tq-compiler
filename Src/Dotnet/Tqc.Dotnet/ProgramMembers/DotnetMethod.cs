using Mono.Cecil;
using Tqc.IR.ProgramMembers;
using Tqc.IR.ProgramMembers.Tq;
using Tqc.IR.References;

namespace Tqc.Dotnet.ProgramMembers;

/// <summary>
/// What a method of the runtime is for: the operators that the language writes on the value of the type it extends, or, for
/// `ReturnsSelf` (`[TqReturnsSelf]` of a protocol and of what implements it), the method that gives back the reference it was called on.
/// </summary>
public enum MethodRole { None, Getter, Indexer, Slice, ReturnsSelf }

public class DotnetMethod(
    string name, ITypeRef? returnType, IReadOnlyList<ITypeRef> parameterTypes, MethodReference reference,
    IReadOnlyList<TqParameter>? typeParameters = null, bool isExtension = false)
    : IMethod, IDotnetMember
{
    public string Name => name;
 
    /// <summary>Null significa void.</summary>
    public ITypeRef? ReturnType => returnType;
    public IReadOnlyList<ITypeRef> ParameterTypes => parameterTypes;
 
    /// <summary>
    /// The generic parameters of the method (`T` of `AllocateArray&lt;T&gt;`). In Tq they are the first parameters of the call,
    /// of the type `type`: `GC.AllocateArray(i8, 10)`. They are not in <see cref="ParameterTypes"/>.
    /// </summary>
    public IReadOnlyList<TqParameter> TypeParameters => typeParameters ?? [];

    public MethodReference Reference => reference;

    /// <summary>
    /// The method gives its result through its last parameter, an `out` one, and returns a `bool` that says whether there is one: in Tq
    /// the parameter is not there and the result is a nullable (`bool TryGet(key, out value)` is `get(key) ?value`).
    /// </summary>
    public bool ResultThroughOut { get; init; }

    /// <summary>What the method is for the operators of the language, when the runtime says it is (`text.len`, `text[i]`, `text[a..b]`).</summary>
    public MethodRole Role { get; init; }
    public bool IsStatic => !reference.HasThis;
    public bool IsConstructor => name == ".ctor";

    /// <summary>
    /// A static method whose first parameter is the one it extends (`this` in C#): `WindowExtensions.Run(window)` is also
    /// `window.Run()`. What the metadata says; false if the assembly of the method cannot be loaded.
    /// </summary>
    public bool IsExtension => IsStatic && parameterTypes.Count > 0
        && (isExtension || Traits == null && Definition is { } definition
            && definition.CustomAttributes.Any(attribute => attribute.AttributeType.FullName == "System.Runtime.CompilerServices.ExtensionAttribute"));

    // What the metadata says; false if the assembly of the method cannot be loaded.
    public bool IsAbstract => Traits?.IsAbstract ?? Definition is { IsAbstract: true };
    public bool IsVirtual => Traits?.IsVirtual ?? Definition is { IsVirtual: true, IsFinal: false };

    /// <summary>
    /// The method does not change what it is called on: it has the `IsReadOnlyAttribute` that C# puts on a `readonly` member of a struct, or it is
    /// an instance method of a `readonly struct`. What the metadata says; false if the assembly of the method cannot be loaded.
    /// </summary>
    public bool IsReadOnly => Traits?.IsReadOnly ?? Definition is { } definition && DotnetMetadata.IsReadOnly(definition);

    /// <summary>What the metadata says, when it was read from the cache of the module (so the assembly is not opened to ask).</summary>
    internal MethodTraits? Traits { get; init; }

    /// <summary>Virtual, abstract and interface methods can be replaced; the last two are always virtual in the metadata.</summary>
    public bool CanBeOverridden => IsVirtual || IsAbstract;

    /// <summary>Whether the parameter is an `out` one: what it refers to is written, and needs no value before the call.</summary>
    public bool IsOut(int parameter) =>
        parameter < reference.Parameters.Count && reference.Parameters[parameter] is { IsOut: true, ParameterType.IsByReference: true };

    private MethodDefinition? Definition
    {
        get
        {
            try { return reference.Resolve(); }
            catch (AssemblyResolutionException) { return null; }
        }
    }
 
    public override string ToString() => $"method {name}";
}
