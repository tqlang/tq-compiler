using Mono.Cecil;
using Tqc.Dotnet.ModuleBuilder;
using Tqc.Dotnet.ProgramMembers;
using Tqc.IR.Nodes;
using Tqc.IR.ProgramMembers.Primitive;
using Tqc.IR.ProgramMembers.Tq;
using GenericParameterTypeRef = Tqc.IR.References.GenericParameterTypeRef;
using ITypeRef = Tqc.IR.References.ITypeRef;
using TypeMetaReference = Tqc.IR.References.TypeMetaReference;
using StructTypeReference = Tqc.IR.References.StructTypeReference;

namespace Tqc.Dotnet;

/// <summary>Regra única de visibilidade: public, protected e protected internal.</summary>
internal static class MemberVisibility
{
    public static bool IsVisible(FieldDefinition field) => field.IsPublic || field.IsFamily || field.IsFamilyOrAssembly;
    public static bool IsVisible(MethodDefinition method) => method.IsPublic || method.IsFamily || method.IsFamilyOrAssembly;

    /// <summary>Uma propriedade é visível se algum acessor é visível.</summary>
    public static bool IsVisible(PropertyDefinition property) =>
        property.GetMethod is { } get && IsVisible(get) || property.SetMethod is { } set && IsVisible(set);
}

/// <summary>
/// Cria os membros. As referências do Cecil são relativas ao <c>declaring</c> (a Reference do tipo dono,
/// já no escopo do assembly que exporta) e usam tipos remapeados; os tipos Tq saem do tradutor.
/// </summary>
sealed internal class MemberReferenceFactory(SignatureRemapper remapper, TqTypeTranslator translator, Func<string, bool>? isOutResult = null, Func<string, SizedInteger?>? sizedOf = null, Func<string, MethodRole>? operatorOf = null)

{
    /// <summary>The generic parameters as parameters of the type `type`, which is what they are in Tq.</summary>
    public static TqParameter[] TypeParametersOf(IEnumerable<GenericParameter> parameters) => TypeParametersNamed(parameters.Select(parameter => parameter.Name));

    public static TqParameter[] TypeParametersNamed(IEnumerable<string> names) => [..names.Select(name =>
        new TqParameter(new IrReference(default, new TypeMetaReference(CompilerStd.Types.Type)), name))];

    /// <summary>What a generic parameter of a type is, for the types of its members; null if it is not one of the type.</summary>
    private static Func<GenericParameter, ITypeRef?> TypeGenerics(IReadOnlyList<TqParameter>? typeParameters) => parameter =>
        parameter.Type == GenericParameterType.Type && typeParameters != null && parameter.Position < typeParameters.Count
            ? new GenericParameterTypeRef(typeParameters[parameter.Position])
            : null;

    /// <summary>The type of a member as `[TqType]` says it is: the attribute itself, or what the manifest of the runtime kept of it (`key`).</summary>
    private ITypeRef Sized(ITypeRef type, Mono.Cecil.ICustomAttributeProvider provider, string? key)
    {
        var kind = TqTypeTranslator.KindOf(provider) ?? (key != null ? sizedOf?.Invoke(key) : null);
        return kind is { } size ? TqTypeTranslator.Sized(type, size) : type;
    }

    public DotnetField Field(FieldDefinition field, TypeReference declaring, IReadOnlyList<TqParameter>? typeParameters = null)
    {
        var type = remapper.Map(field.FieldType, declaring, null);
        var reference = new FieldReference(field.Name, type, declaring);

        return new DotnetField(
            field.Name,
            Sized(translator.Translate(type, TypeGenerics(typeParameters)), field, field.FullName),
            reference,
            isStatic: field.IsStatic,
            isConstant: field.IsLiteral,
            constant: field.HasConstant ? field.Constant : null);
    }

    public DotnetMethod Method(MethodDefinition method, TypeReference declaring, IReadOnlyList<TqParameter>? typeParameters = null)
    {
        var reference = MethodReference(method, declaring);

        // `T` of a generic method is a parameter of the type `type`, given first in the call.
        var methodParameters = TypeParametersOf(reference.GenericParameters);
        var ofType = TypeGenerics(typeParameters);

        ITypeRef? Generic(GenericParameter parameter) =>
            parameter.Type == GenericParameterType.Method
                ? parameter.Position < methodParameters.Length ? new GenericParameterTypeRef(methodParameters[parameter.Position]) : null
                : ofType(parameter);

        // `[DoesNotReturn]` is `noreturn`; `[return: MaybeNull]` (what `T?` of a generic is, without `Nullable<T>`) is `?T`.
        var returns = method.HasCustomAttributes && method.CustomAttributes.Any(attribute => attribute.AttributeType.FullName == "System.Diagnostics.CodeAnalysis.DoesNotReturnAttribute")
            ? new StructTypeReference(CompilerStd.Types.NoReturn)
            : translator.TranslateReturn(reference.ReturnType, Generic);

        if (returns is { }) returns = Sized(returns, method.MethodReturnType, method.FullName + "#return");

        if (returns is { } && method.MethodReturnType.HasCustomAttributes
            && method.MethodReturnType.CustomAttributes.Any(attribute => attribute.AttributeType.FullName == "System.Diagnostics.CodeAnalysis.MaybeNullAttribute")
            && !CompilerStd.Types.IsNullable(returns, out _) && returns is not UnsupportedTypeRef)
            returns = CompilerStd.Types.NullableOf(returns);

        // `[TqReturnValue]` on the last `out` parameter: no such parameter, and the result is a nullable of what it refers to.
        var throughOut = isOutResult != null && isOutResult(method.FullName)
            && reference.Parameters is [.., { ParameterType: ByReferenceType }];
        var parameters = throughOut ? reference.Parameters.Take(reference.Parameters.Count - 1).ToList() : reference.Parameters.ToList();
        if (throughOut)
        {
            var result = translator.Translate(((ByReferenceType)reference.Parameters[^1].ParameterType).ElementType, Generic);
            returns = result is UnsupportedTypeRef ? returns : CompilerStd.Types.NullableOf(result);
        }

        return new DotnetMethod(
            method.Name,
            returns,
            parameters.Select((p, index) => Sized(translator.Translate(p.ParameterType, Generic), method.Parameters[index], method.FullName + "#" + index)).ToArray(),
            reference,
            methodParameters,
            isExtension: method.IsStatic && method.HasCustomAttributes
                && method.CustomAttributes.Any(attribute => attribute.AttributeType.FullName == "System.Runtime.CompilerServices.ExtensionAttribute"))
        {
            // From the definition that is at hand: an assembly that is only in memory (the runtime) cannot be opened again to ask.
            Traits = new MethodTraits(method.IsAbstract, method.IsVirtual && !method.IsFinal, DotnetMetadata.IsReadOnly(method)),
            ResultThroughOut = throughOut,
            Role = operatorOf?.Invoke(method.FullName) ?? MethodRole.None,
        };
    }

    public DotnetProperty Property(PropertyDefinition property, TypeReference declaring, IReadOnlyList<TqParameter>? typeParameters = null) => new(
        property.Name,
        Sized(translator.Translate(remapper.Map(property.PropertyType, declaring, null), TypeGenerics(typeParameters)), property, property.FullName),
        property.Parameters.Select(p => Sized(translator.Translate(remapper.Map(p.ParameterType, declaring, null), TypeGenerics(typeParameters)), p, null)).ToArray(),
        property.GetMethod is { } get && MemberVisibility.IsVisible(get) ? MethodReference(get, declaring) : null,
        property.SetMethod is { } set && MemberVisibility.IsVisible(set) ? MethodReference(set, declaring) : null,
        property.GetMethod is { } getDefinition && MemberVisibility.IsVisible(getDefinition) ? Method(getDefinition, declaring, typeParameters) : null,
        property.SetMethod is { } setDefinition && MemberVisibility.IsVisible(setDefinition) ? Method(setDefinition, declaring, typeParameters) : null);

    /// <summary>An event: the delegate it takes and its accessors, as methods.</summary>
    public DotnetEvent Event(EventDefinition definition, TypeReference declaring, IReadOnlyList<TqParameter>? typeParameters = null) => new(
        definition.Name,
        translator.Translate(remapper.Map(definition.EventType, declaring, null), TypeGenerics(typeParameters)),
        definition.AddMethod is { } add && MemberVisibility.IsVisible(add) ? Method(add, declaring, typeParameters) : null,
        definition.RemoveMethod is { } remove && MemberVisibility.IsVisible(remove) ? Method(remove, declaring, typeParameters) : null);

    public MethodReference MethodReference(MethodDefinition method, TypeReference declaring)
    {
        // O retorno é só um placeholder: precisa existir antes para que os generics de método sejam copiados
        // e os tipos da assinatura possam apontar para eles.
        var reference = new MethodReference(method.Name, method.ReturnType, declaring)
        {
            HasThis = method.HasThis,
            ExplicitThis = method.ExplicitThis,
            CallingConvention = method.CallingConvention,
        };

        foreach (var parameter in method.GenericParameters)
            reference.GenericParameters.Add(new GenericParameter(parameter.Name, reference));

        reference.ReturnType = remapper.Map(method.ReturnType, declaring, reference);

        foreach (var parameter in method.Parameters)
        {
            reference.Parameters.Add(new ParameterDefinition(
                parameter.Name,
                parameter.Attributes,
                remapper.Map(parameter.ParameterType, declaring, reference)));
        }

        return reference;
    }
}