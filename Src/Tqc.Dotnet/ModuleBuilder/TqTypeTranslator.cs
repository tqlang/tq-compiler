using Mono.Cecil;
using Tqc.IR;
using Tqc.IR.Nodes;
using Tqc.IR.ProgramMembers;
using Tqc.IR.ProgramMembers.Primitive;
using Tqc.IR.References;

namespace Tqc.Dotnet.ModuleBuilder;

/// <summary>
/// Formas de tipo .NET que a IR ainda não sabe representar (arrays, ponteiros, generics, delegates...).
/// Não derruba o build: o membro continua existindo e a referência de Cecil dele segue válida para o emissor.
/// </summary>
public sealed record UnsupportedTypeRef(string Name) : Ref, ITypeRef;
public sealed record DotnetCharacterTypeRef() : Ref, ITypeRef;

/// <summary>
/// Único lugar que conhece o mapeamento tipo .NET -> ITypeRef do Tq.
/// <paramref name="lookup"/> devolve o nó do builder para um tipo nomeado (ou null se não resolvível).
/// </summary>
/// <summary>`TqTypeKind` of `Tq.Runtime`, which this project does not reference: the numbers are the same.</summary>
public enum SizedInteger { I32 = 0, U32 = 1 }

sealed internal class TqTypeTranslator(Func<TypeReference, TypeNode?> lookup, string? sliceType = null, string? rangeType = null)
{
    // Every primitive is a member of Std.Types, created by the compiler. Sizes are in bits.
    private static readonly StdTypes Std = CompilerStd.Types;

    private static readonly Dictionary<string, ITypeRef> Primitives = new()
    {
        ["System.Boolean"] = new StructTypeReference(Std.Bool),

        ["System.SByte"]   = new StructTypeReference(Std.IntegerOf(signed: true,  bitSize: 8)),
        ["System.Byte"]    = new StructTypeReference(Std.IntegerOf(signed: false, bitSize: 8)),
        ["System.Int16"]   = new StructTypeReference(Std.IntegerOf(signed: true,  bitSize: 16)),
        ["System.UInt16"]  = new StructTypeReference(Std.IntegerOf(signed: false, bitSize: 16)),
        ["System.Int64"]   = new StructTypeReference(Std.IntegerOf(signed: true,  bitSize: 64)),
        ["System.UInt64"]  = new StructTypeReference(Std.IntegerOf(signed: false, bitSize: 64)),
        ["System.Int128"]  = new StructTypeReference(Std.IntegerOf(signed: true,  bitSize: 128)),
        ["System.UInt128"] = new StructTypeReference(Std.IntegerOf(signed: false, bitSize: 128)),

        ["System.Int32"]   = new StructTypeReference(Std.Natural(signed: true)),
        ["System.UInt32"]  = new StructTypeReference(Std.Natural(signed: false)),

        ["System.IntPtr"]  = new StructTypeReference(Std.Native(signed: true)),
        ["System.UIntPtr"] = new StructTypeReference(Std.Native(signed: false)),

        ["System.Char"]    = new DotnetCharacterTypeRef(),
        ["System.Text.Rune"] = new StructTypeReference(Std.Char),

        ["System.Half"]    = new StructTypeReference(Std.FloatOf(16)),
        ["System.Single"]  = new StructTypeReference(Std.FloatOf(32)),
        ["System.Double"]  = new StructTypeReference(Std.FloatOf(64)),

        ["System.String"]  = new StructTypeReference(Std.String),

        // `object` is `*opaque`: a reference to whatever, which can only be handled through a reference.
        ["System.Object"]  = CompilerStd.Types.RefOf(new StructTypeReference(Std.Opaque)),

        // Decimal stays out: it remains a struct.
    };

    /// <summary>
    /// What `[TqType]` says about a member: the natural `int` or `uint` it is applied to is the `i32` or `u32`, also inside a reference, a slice
    /// or a nullable. What is not a natural integer of that sign is left as it is.
    /// </summary>
    public static ITypeRef Sized(ITypeRef type, SizedInteger kind)
    {
        var signed = kind == SizedInteger.I32;
        var natural = new StructTypeReference(Std.Natural(signed));

        if (type.Equals(natural)) return new StructTypeReference(Std.IntegerOf(signed, 32));
        if (CompilerStd.Types.IsRef(type, out var referred)) return CompilerStd.Types.RefOf(Sized(referred, kind));
        if (CompilerStd.Types.IsNullable(type, out var value)) return CompilerStd.Types.NullableOf(Sized(value, kind));
        if (type is SliceTypeRef slice) return new SliceTypeRef(Sized(slice.Element, kind));
        return type;
    }

    /// <summary>The kind of a `[TqType]` of a member, if it has one. Read by name: the attribute is of `Tq.Runtime`, which the module does not reference.</summary>
    public static SizedInteger? KindOf(Mono.Cecil.ICustomAttributeProvider? provider) =>
        provider is { HasCustomAttributes: true }
            && provider.CustomAttributes.FirstOrDefault(attribute => attribute.AttributeType.FullName == "Tq.TqTypeAttribute") is { ConstructorArguments: [{ Value: int kind }] }
            ? (SizedInteger)kind
            : null;

    /// <summary>Tipo de retorno: null significa void (a IR não tem referência para void).</summary>
    public ITypeRef? TranslateReturn(TypeReference type, Func<GenericParameter, ITypeRef?>? generics = null) =>
        type.FullName == "System.Void" ? null : Translate(type, generics);

    /// <summary>Tipo de valor (campo, parâmetro, propriedade). Nunca devolve null.</summary>
    /// <param name="generics">
    /// What a generic parameter of the member is (the method's own `T`): null when it is not one it knows,
    /// which makes the type unsupported.
    /// </param>
    public ITypeRef Translate(TypeReference type, Func<GenericParameter, ITypeRef?>? generics = null) => type switch
    {
        // ref/out: uma referência ao tipo
        ByReferenceType byRef => CompilerStd.Types.RefOf(Translate(byRef.ElementType, generics)),

        // modreq/modopt e pinned só importam para o emissor
        RequiredModifierType modifier => Translate(modifier.ElementType, generics),
        OptionalModifierType modifier => Translate(modifier.ElementType, generics),
        PinnedType pinned             => Translate(pinned.ElementType, generics),

        // `T[]` is a slice `[]T`; an array with more dimensions has no equivalent.
        ArrayType { Rank: 1 } array => TranslateArray(array, generics),

        GenericParameter parameter => generics?.Invoke(parameter) ?? Unsupported(type),

        // Sem representação na IR por enquanto
        GenericInstanceType instance => TranslateInstance(instance, generics),

        // `T*` is an unmanaged pointer: `UnsafePtr(T)`, and `void*` is `UnsafePtr(Opaque)`.
        PointerType pointer => TranslatePointer(pointer, generics),

        FunctionPointerType or ArrayType or SentinelType
            => Unsupported(type),

        _ => TranslateNamed(type),
    };

    private ITypeRef TranslatePointer(PointerType pointer, Func<GenericParameter, ITypeRef?>? generics)
    {
        if (pointer.ElementType.FullName == "System.Void") return CompilerStd.Types.UnsafePtrOf(new StructTypeReference(Std.Opaque));

        var pointee = Translate(pointer.ElementType, generics);
        return pointee is UnsupportedTypeRef ? Unsupported(pointer) : CompilerStd.Types.UnsafePtrOf(pointee);
    }

    /// <summary>
    /// `List&lt;T&gt;` with its arguments: an application of the generic struct, as `List(T)` is in Tq. A class is
    /// by reference, and so is a generic interface or delegate.
    /// </summary>
    private ITypeRef TranslateInstance(GenericInstanceType instance, Func<GenericParameter, ITypeRef?>? generics)
    {
        // The type that has the role of the slice (`Tq.Runtime` says which it is) is `[]T`.
        if (sliceType != null && instance.ElementType.FullName == sliceType && instance.GenericArguments.Count == 1)
        {
            var element = Translate(instance.GenericArguments[0], generics);
            return element is UnsupportedTypeRef ? Unsupported(instance) : new SliceTypeRef(element);
        }

        // The type that has the role of the range is `Range(T)`, which is what `a..b` is.
        if (rangeType != null && instance.ElementType.FullName == rangeType && instance.GenericArguments.Count == 1)
        {
            var element = Translate(instance.GenericArguments[0], generics);
            return element is UnsupportedTypeRef ? Unsupported(instance) : CompilerStd.Types.RangeOf(element);
        }

        // `Nullable<T>` is `?T`.
        if (instance.ElementType.FullName == "System.Nullable`1" && instance.GenericArguments.Count == 1)
        {
            var value = Translate(instance.GenericArguments[0], generics);
            return value is UnsupportedTypeRef ? Unsupported(instance) : CompilerStd.Types.NullableOf(value);
        }

        var node = lookup(instance.ElementType);
        if (node is not { Kind: TypeKind.Class or TypeKind.Struct or TypeKind.Interface or TypeKind.Delegate, DotnetType: IStruct definition }
            || definition.Parameters.Count != instance.GenericArguments.Count)
            return Unsupported(instance);

        var arguments = new List<IrExpression>();
        foreach (var argument in instance.GenericArguments)
        {
            var translated = Translate(argument, generics);
            // The `char` of .NET (`ReadOnlySpan<char>`) is written as the `char16` keyword is: a reference to the type itself.
            var written = translated is DotnetCharacterTypeRef character ? new IrReference(default, character) : TypeExpressions.Of(translated, default);
            if (translated is UnsupportedTypeRef || written is not { } expression)
                return Unsupported(instance);

            arguments.Add(expression);
        }

        var applied = new StructTypeReference(GenericInstanceTable.Shared.GetOrAdd(definition, [..arguments]));
        return node.Kind is TypeKind.Class or TypeKind.Interface or TypeKind.Delegate ? CompilerStd.Types.RefOf(applied) : applied;
    }

    private ITypeRef TranslateArray(ArrayType array, Func<GenericParameter, ITypeRef?>? generics)
    {
        var element = Translate(array.ElementType, generics);
        return element is UnsupportedTypeRef ? Unsupported(array) : new SliceTypeRef(element);
    }

    private ITypeRef TranslateNamed(TypeReference type)
    {
        if (Primitives.TryGetValue(type.FullName, out var primitive)) return primitive;

        var node = lookup(type);
        if (node?.DotnetType is not { } dotnetType) return Unsupported(type);

        return node.Kind switch
        {
            TypeKind.Class     => CompilerStd.Types.RefOf(new StructTypeReference((IStruct)dotnetType)),
            TypeKind.Struct    => new StructTypeReference((IStruct)dotnetType),
            TypeKind.Enum      => new StructTypeReference((IStruct)dotnetType),
            // An interface is only ever referred to: what a member gives or takes is `*IWindow`.
            TypeKind.Interface => CompilerStd.Types.RefOf(new ProtocolTypeReference((IProtocol)dotnetType)),
            TypeKind.Delegate  => CompilerStd.Types.RefOf(new StructTypeReference((IStruct)dotnetType)),

            _ => Unsupported(type), // StaticClass não é tipo de valor
        };
    }

    private static UnsupportedTypeRef Unsupported(TypeReference type) =>
        new(type is GenericParameter ? type.Name : type.FullName);
}