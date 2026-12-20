using Mono.Cecil;

namespace Tqc.Dotnet.Cache;

/// <summary>
/// The references of Cecil (how a type, a method or a field is addressed from the code), as what they are made of: the names, the
/// assembly they are in, the generic arguments. Reading them back does not need the assemblies: the module that they belong to is
/// one made for the purpose, whose resolver opens an assembly only when something asks for the definition (the backend, to emit).
/// </summary>
internal static class CecilCodec
{
    private enum TypeKindTag : byte
    {
        Named, GenericParameter, Array, ByReference, Pointer, Pinned, RequiredModifier, OptionalModifier, GenericInstance, Unsupported, Sentinel,
    }

    // ── Writing ──────────────────────────────────────────────────────────────────────

    public static void WriteAssemblyName(CacheWriter writer, AssemblyNameReference name)
    {
        writer.String(name.Name);
        writer.Version(name.Version);
        writer.String(name.Culture);
        writer.Bytes(name.PublicKeyToken);
        writer.Int((int)name.HashAlgorithm);
    }

    private static void WriteScope(CacheWriter writer, IMetadataScope scope)
    {
        switch (scope)
        {
            case AssemblyNameReference assembly:
                writer.Byte(0);
                WriteAssemblyName(writer, assembly);
                break;

            // A type seen from the module that defines it.
            case ModuleDefinition module:
                writer.Byte(0);
                WriteAssemblyName(writer, module.Assembly.Name);
                break;

            case ModuleReference module:
                writer.Byte(1);
                writer.String(module.Name);
                break;

            default: throw new CacheNotSupportedException($"Scope {scope.GetType().Name}.");
        }
    }

    public static void WriteType(CacheWriter writer, TypeReference type)
    {
        switch (type)
        {
            case GenericParameter parameter:
                writer.Byte((byte)TypeKindTag.GenericParameter);
                writer.Bool(parameter.Type == GenericParameterType.Method);
                writer.Int(parameter.Position);
                writer.String(parameter.Name);
                break;

            case ArrayType array:
                writer.Byte((byte)TypeKindTag.Array);
                writer.Int(array.Rank);
                WriteType(writer, array.ElementType);
                break;

            case ByReferenceType byReference:
                writer.Byte((byte)TypeKindTag.ByReference);
                WriteType(writer, byReference.ElementType);
                break;

            case PointerType pointer:
                writer.Byte((byte)TypeKindTag.Pointer);
                WriteType(writer, pointer.ElementType);
                break;

            case PinnedType pinned:
                writer.Byte((byte)TypeKindTag.Pinned);
                WriteType(writer, pinned.ElementType);
                break;

            case RequiredModifierType required:
                writer.Byte((byte)TypeKindTag.RequiredModifier);
                WriteType(writer, required.ModifierType);
                WriteType(writer, required.ElementType);
                break;

            case OptionalModifierType optional:
                writer.Byte((byte)TypeKindTag.OptionalModifier);
                WriteType(writer, optional.ModifierType);
                WriteType(writer, optional.ElementType);
                break;

            case SentinelType sentinel:
                writer.Byte((byte)TypeKindTag.Sentinel);
                WriteType(writer, sentinel.ElementType);
                break;

            case GenericInstanceType instance:
                writer.Byte((byte)TypeKindTag.GenericInstance);
                WriteType(writer, instance.ElementType);
                writer.Int(instance.GenericArguments.Count);
                foreach (var argument in instance.GenericArguments) WriteType(writer, argument);
                break;

            // A function pointer is not something Tq can write: only its name is kept, for what says that it is not supported.
            case FunctionPointerType:
                writer.Byte((byte)TypeKindTag.Unsupported);
                writer.String(type.FullName);
                break;

            default:
                writer.Byte((byte)TypeKindTag.Named);
                writer.Bool(type.IsValueType);
                writer.String(type.Namespace);
                writer.String(type.Name);

                writer.Bool(type.DeclaringType != null);
                if (type.DeclaringType != null) WriteType(writer, type.DeclaringType);
                else WriteScope(writer, type.Scope);

                writer.Int(type.GenericParameters.Count);
                foreach (var parameter in type.GenericParameters) writer.String(parameter.Name);
                break;
        }
    }

    public static void WriteField(CacheWriter writer, FieldReference field)
    {
        writer.String(field.Name);
        WriteType(writer, field.DeclaringType);
        WriteType(writer, field.FieldType);
    }

    public static void WriteMethod(CacheWriter writer, MethodReference method)
    {
        writer.String(method.Name);
        writer.Bool(method.HasThis);
        writer.Bool(method.ExplicitThis);
        writer.Int((int)method.CallingConvention);
        WriteType(writer, method.DeclaringType);

        writer.Int(method.GenericParameters.Count);
        foreach (var parameter in method.GenericParameters) writer.String(parameter.Name);

        WriteType(writer, method.ReturnType);

        writer.Int(method.Parameters.Count);
        foreach (var parameter in method.Parameters)
        {
            writer.String(parameter.Name);
            writer.Int((int)parameter.Attributes);
            WriteType(writer, parameter.ParameterType);
        }
    }

    // ── Reading ──────────────────────────────────────────────────────────────────────

    /// <summary>What reading needs: the module the references are given to, and the owners that the generic parameters point at.</summary>
    public sealed class Context(ModuleDefinition module)
    {
        private readonly Dictionary<string, AssemblyNameReference> _scopes = [];

        public ModuleDefinition Module => module;
        public TypeReference? Declaring { get; set; }
        public MethodReference? Method { get; set; }

        public AssemblyNameReference Scope(AssemblyNameReference name)
        {
            var key = $"{name.FullName}|{name.HashAlgorithm}";
            if (!_scopes.TryGetValue(key, out var scope)) _scopes[key] = scope = name;
            return scope;
        }
    }

    public static AssemblyNameReference ReadAssemblyName(CacheReader reader)
    {
        var name = reader.RequiredString();
        var version = reader.Version();
        return new AssemblyNameReference(name, version)
        {
            Culture = reader.String() ?? "",
            PublicKeyToken = reader.Bytes(),
            HashAlgorithm = (AssemblyHashAlgorithm)reader.Int(),
        };
    }

    private static IMetadataScope ReadScope(CacheReader reader, Context context) => reader.Byte() switch
    {
        0 => context.Scope(ReadAssemblyName(reader)),
        1 => new ModuleReference(reader.RequiredString()),
        _ => throw new InvalidDataException("Unknown scope."),
    };

    public static TypeReference ReadType(CacheReader reader, Context context)
    {
        switch ((TypeKindTag)reader.Byte())
        {
            case TypeKindTag.GenericParameter:
            {
                var ofMethod = reader.Bool();
                var position = reader.Int();
                var name = reader.String() ?? "";

                // The ones that the declaration owns, as the builder made them; a parameter that its owner does not have stays alone.
                var owners = ofMethod ? context.Method?.GenericParameters : context.Declaring?.GenericParameters;
                if (owners != null && position < owners.Count) return owners[position];

                // A parameter that its owner does not have is given one of its own, with the names that are missing.
                IGenericParameterProvider orphanOwner = ofMethod
                    ? new MethodReference("", context.Module.TypeSystem.Void, new TypeReference("", "", context.Module, null))
                    : new TypeReference("", "", context.Module, null);
                for (var i = 0; i <= position; i++) orphanOwner.GenericParameters.Add(new GenericParameter(i == position ? name : $"T{i}", orphanOwner));
                return orphanOwner.GenericParameters[position];
            }

            case TypeKindTag.Array:
            {
                var rank = reader.Int();
                var element = ReadType(reader, context);
                return rank == 1 ? new ArrayType(element) : new ArrayType(element, rank);
            }

            case TypeKindTag.ByReference: return new ByReferenceType(ReadType(reader, context));
            case TypeKindTag.Pointer:     return new PointerType(ReadType(reader, context));
            case TypeKindTag.Pinned:      return new PinnedType(ReadType(reader, context));
            case TypeKindTag.Sentinel:    return new SentinelType(ReadType(reader, context));

            case TypeKindTag.RequiredModifier:
            {
                var modifier = ReadType(reader, context);
                return new RequiredModifierType(modifier, ReadType(reader, context));
            }

            case TypeKindTag.OptionalModifier:
            {
                var modifier = ReadType(reader, context);
                return new OptionalModifierType(modifier, ReadType(reader, context));
            }

            case TypeKindTag.GenericInstance:
            {
                var instance = new GenericInstanceType(ReadType(reader, context));
                for (var count = reader.Int(); count > 0; count--) instance.GenericArguments.Add(ReadType(reader, context));
                return instance;
            }

            case TypeKindTag.Unsupported:
                return new TypeReference("", reader.RequiredString(), context.Module, context.Module.TypeSystem.CoreLibrary);

            case TypeKindTag.Named:
            {
                var isValueType = reader.Bool();
                var @namespace = reader.String() ?? "";
                var name = reader.RequiredString();

                TypeReference reference;
                if (reader.Bool())
                {
                    var declaring = ReadType(reader, context);
                    reference = new TypeReference(@namespace, name, context.Module, declaring.Scope, isValueType) { DeclaringType = declaring };
                }
                else
                {
                    reference = new TypeReference(@namespace, name, context.Module, ReadScope(reader, context), isValueType);
                }

                for (var count = reader.Int(); count > 0; count--)
                    reference.GenericParameters.Add(new GenericParameter(reader.RequiredString(), reference));

                return reference;
            }

            default: throw new InvalidDataException("Unknown type.");
        }
    }

    public static FieldReference ReadField(CacheReader reader, Context context)
    {
        var name = reader.RequiredString();
        var declaring = ReadType(reader, context);

        context.Declaring = declaring;
        context.Method = null;
        return new FieldReference(name, ReadType(reader, context), declaring);
    }

    public static MethodReference ReadMethod(CacheReader reader, Context context)
    {
        var name = reader.RequiredString();
        var hasThis = reader.Bool();
        var explicitThis = reader.Bool();
        var convention = (MethodCallingConvention)reader.Int();
        var declaring = ReadType(reader, context);

        // The placeholder return type, as in the builder: the generic parameters have to exist before the signature that uses them.
        var method = new MethodReference(name, context.Module.TypeSystem.Void, declaring)
        {
            HasThis = hasThis,
            ExplicitThis = explicitThis,
            CallingConvention = convention,
        };

        for (var count = reader.Int(); count > 0; count--) method.GenericParameters.Add(new GenericParameter(reader.RequiredString(), method));

        context.Declaring = declaring;
        context.Method = method;

        method.ReturnType = ReadType(reader, context);

        for (var count = reader.Int(); count > 0; count--)
        {
            var parameterName = reader.String() ?? "";
            var attributes = (ParameterAttributes)reader.Int();
            method.Parameters.Add(new ParameterDefinition(parameterName, attributes, ReadType(reader, context)));
        }

        return method;
    }
}
