using Mono.Cecil;
using Tqc.Dotnet.ProgramMembers;
using Tqc.IR;
using Tqc.IR.Nodes;
using Tqc.IR.ProgramMembers;
using Tqc.IR.ProgramMembers.Primitive;
using Tqc.IR.ProgramMembers.Tq;
using Tqc.IR.References;

namespace Tqc.Dotnet.Cache;

/// <summary>The kinds of type of a module, as they are told apart in the cache.</summary>
internal enum TypeCode : byte { StaticClass, Class, Struct, Enum, Interface, GenericInterface, Delegate }

internal enum MemberCode : byte { Field, Property, Event, MethodGroup, Type }

internal enum TypeRefCode : byte { None, Struct, Protocol, Slice, Array, GenericParameter, Unsupported, Character }

internal enum StructCode : byte { Dotnet, Primitive, Instance }

internal enum ArgumentCode : byte { Type, Integer, Boolean }

internal enum ConstantCode : byte { None, Bool, Char, SByte, Byte, Short, UShort, Int, UInt, Long, ULong, Single, Double, String }

/// <summary>
/// Writes a module of .NET as it is after the builder: the types, what each one has, and the types of Tq that the members are
/// written with. The types come first, all of them, because a member can name any type (itself too): to know which they are the
/// module is written once to nowhere and then for real. The sharing that matters is kept: a type, a method (an extension is in
/// two groups) and a generic parameter are written once, and named after that.
/// </summary>
internal sealed class DotnetModuleWriter
{
    private readonly List<IDotnetType> _types = [];
    private readonly Dictionary<IDotnetType, int> _typeIds = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<TqParameter, (int Type, int Index)> _typeParameters = new(ReferenceEqualityComparer.Instance);

    // These start again in each pass: they are numbered in the order that they are written.
    private Dictionary<DotnetMethod, int> _methodIds = new(ReferenceEqualityComparer.Instance);
    private Dictionary<TqParameter, int> _methodParameters = new(ReferenceEqualityComparer.Instance);

    private CacheWriter _writer = null!;

    public static void Write(BinaryWriter output, DotnetModule module)
    {
        var self = new DotnetModuleWriter();

        using (var discard = new BinaryWriter(Stream.Null)) self.WriteAll(new CacheWriter(discard), module);

        var known = self._types.Count;
        self.WriteAll(new CacheWriter(output), module);
        if (self._types.Count != known) throw new CacheNotSupportedException("A type was found only when the types were already written.");
    }

    private void WriteAll(CacheWriter writer, DotnetModule module)
    {
        _writer = writer;
        _methodIds = new Dictionary<DotnetMethod, int>(ReferenceEqualityComparer.Instance);
        _methodParameters = new Dictionary<TqParameter, int>(ReferenceEqualityComparer.Instance);

        writer.Int(module.Assemblies.Length);
        foreach (var assembly in module.Assemblies)
        {
            CecilCodec.WriteAssemblyName(writer, assembly.Name);
            writer.String(assembly.MainModule.FileName);
        }

        writer.Int(_types.Count);
        foreach (var type in _types) WriteShell(type);

        WriteNamespace(module.RootNamespace);

        // The list grows while it is walked: what a type names that is not in the namespaces comes in after it.
        for (var i = 0; i < _types.Count; i++) WriteBody(_types[i]);
    }

    // ── The types ────────────────────────────────────────────────────────────────────

    private static TypeCode CodeOf(IDotnetType type) => type switch
    {
        DotnetStaticClass => TypeCode.StaticClass,
        DotnetDelegate => TypeCode.Delegate,
        DotnetClass => TypeCode.Class,
        DotnetStruct => TypeCode.Struct,
        DotnetEnum => TypeCode.Enum,
        DotnetGenericInterface => TypeCode.GenericInterface,
        DotnetInterface => TypeCode.Interface,
        _ => throw new CacheNotSupportedException($"Type {type.GetType().Name}."),
    };

    private static IReadOnlyList<TqParameter> ParametersOf(IDotnetType type) => type switch
    {
        DotnetClass @class => @class.Parameters,
        DotnetStruct structure => structure.Parameters,
        DotnetGenericInterface generic => generic.Parameters,
        _ => [],
    };

    private int TypeId(IDotnetType type)
    {
        if (_typeIds.TryGetValue(type, out var id)) return id;

        id = _types.Count;
        _types.Add(type);
        _typeIds.Add(type, id);

        var parameters = ParametersOf(type);
        for (var i = 0; i < parameters.Count; i++) _typeParameters[parameters[i]] = (id, i);

        return id;
    }

    private void WriteShell(IDotnetType type)
    {
        _writer.Byte((byte)CodeOf(type));
        _writer.String(type.Name);
        CecilCodec.WriteType(_writer, type.TypeReference);

        var parameters = ParametersOf(type);
        _writer.Int(parameters.Count);
        foreach (var parameter in parameters) _writer.String(parameter.Name);

        // What the metadata says, asked now so that the assembly is not opened to ask later.
        var (isAbstract, isFinal) = type switch
        {
            DotnetClass @class => (@class.IsAbstract, @class.IsFinal),
            DotnetStruct structure => (structure.IsAbstract, structure.IsFinal),
            DotnetEnum enumeration => (enumeration.IsAbstract, enumeration.IsFinal),
            DotnetInterface @interface => (@interface.IsAbstract, @interface.IsFinal),
            _ => (false, false),
        };
        _writer.Bool(isAbstract);
        _writer.Bool(isFinal);
    }

    private void WriteBody(IDotnetType type)
    {
        switch (type)
        {
            case DotnetStaticClass staticClass:
                WriteMembers(staticClass.Members);
                WriteTypeTable(staticClass.NestedStaticClasses);
                break;

            case DotnetClass @class:
                WriteTypeRef(@class.BaseType);
                WriteTypeRefs(@class.Implements);
                WriteMembers(@class.Members);
                break;

            case DotnetStruct structure:
                WriteTypeRef(structure.ObjectType);
                WriteTypeRefs(structure.Implements);
                WriteMembers(structure.Members);
                break;

            case DotnetEnum enumeration:
                WriteTypeRef(enumeration.ObjectType);
                WriteMembers(enumeration.Members);
                break;

            case DotnetInterface @interface:
                WriteTypeRef(@interface.ObjectType);
                WriteTypeRefs(@interface.ParentInterfaces);
                WriteMembers(@interface.Members);
                break;

            default: throw new CacheNotSupportedException($"Type {type.GetType().Name}.");
        }
    }

    private void WriteTypeTable(System.Collections.Immutable.ImmutableDictionary<string, DotnetStaticClass>? table)
    {
        _writer.Int(table == null ? -1 : table.Count);
        if (table == null) return;

        foreach (var (name, type) in table)
        {
            _writer.String(name);
            _writer.Int(TypeId(type));
        }
    }

    // ── The namespaces ───────────────────────────────────────────────────────────────

    private void WriteNamespace(DotnetNamespace @namespace)
    {
        _writer.String(@namespace.Name);

        _writer.Int(@namespace.Namespaces.Count);
        foreach (var (name, child) in @namespace.Namespaces)
        {
            _writer.String(name);
            switch (child)
            {
                case DotnetNamespace nested:
                    _writer.Bool(false);
                    WriteNamespace(nested);
                    break;

                case DotnetStaticClass staticClass:
                    _writer.Bool(true);
                    _writer.Int(TypeId(staticClass));
                    break;

                default: throw new CacheNotSupportedException($"Namespace {child.GetType().Name}.");
            }
        }

        _writer.Int(@namespace.Types.Count);
        foreach (var (name, type) in @namespace.Types)
        {
            _writer.String(name);
            _writer.Int(TypeId(type));
        }
    }

    // ── The members ──────────────────────────────────────────────────────────────────

    private void WriteMembers(System.Collections.Immutable.ImmutableDictionary<string, IMember>? members)
    {
        _writer.Int(members == null ? -1 : members.Count);
        if (members == null) return;

        foreach (var (name, member) in members)
        {
            _writer.String(name);
            switch (member)
            {
                case DotnetField field:
                    _writer.Byte((byte)MemberCode.Field);
                    WriteField(field);
                    break;

                case DotnetProperty property:
                    _writer.Byte((byte)MemberCode.Property);
                    WriteProperty(property);
                    break;

                case DotnetEvent @event:
                    _writer.Byte((byte)MemberCode.Event);
                    _writer.String(@event.Name);
                    WriteTypeRef(@event.Type);
                    WriteMethod(@event.Add);
                    WriteMethod(@event.Remove);
                    break;

                case DotnetMethodGroup group:
                    _writer.Byte((byte)MemberCode.MethodGroup);
                    _writer.String(group.Name);
                    _writer.Int(group.Methods.Length);
                    foreach (var method in group.Methods) WriteMethod(method);
                    _writer.Int(group.Extensions.Length);
                    foreach (var method in group.Extensions) WriteMethod(method);
                    break;

                case IDotnetType type:
                    _writer.Byte((byte)MemberCode.Type);
                    _writer.Int(TypeId(type));
                    break;

                default: throw new CacheNotSupportedException($"Member {member.GetType().Name}.");
            }
        }
    }

    private void WriteField(DotnetField field)
    {
        _writer.String(field.Name);
        WriteTypeRef(field.Type);
        CecilCodec.WriteField(_writer, field.Reference);
        _writer.Bool(field.IsStatic);
        _writer.Bool(field.IsConstant);
        WriteConstant(field.Constant);
    }

    private void WriteProperty(DotnetProperty property)
    {
        _writer.String(property.Name);
        WriteTypeRef(property.Type);
        WriteTypeRefs(property.IndexParameterTypes);

        foreach (var accessor in new[] { property.Getter, property.Setter })
        {
            _writer.Bool(accessor != null);
            if (accessor != null) CecilCodec.WriteMethod(_writer, accessor);
        }

        WriteMethod(property.GetMethod);
        WriteMethod(property.SetMethod);
    }

    /// <summary>A method is written where it is first found, and the next times by its number.</summary>
    private void WriteMethod(DotnetMethod? method)
    {
        if (method == null) { _writer.Int(0); return; }

        if (_methodIds.TryGetValue(method, out var id)) { _writer.Int(2 + id); return; }

        _methodIds.Add(method, _methodIds.Count);
        _writer.Int(1);

        _writer.String(method.Name);

        // The generic parameters first: the types after them can be one.
        _writer.Int(method.TypeParameters.Count);
        foreach (var parameter in method.TypeParameters)
        {
            _methodParameters[parameter] = _methodParameters.Count;
            _writer.String(parameter.Name);
        }

        WriteTypeRef(method.ReturnType);
        WriteTypeRefs(method.ParameterTypes);
        CecilCodec.WriteMethod(_writer, method.Reference);

        _writer.Bool(method.IsExtension);
        _writer.Bool(method.IsAbstract);
        _writer.Bool(method.IsVirtual);
        _writer.Bool(method.IsReadOnly);
    }

    private void WriteConstant(object? constant)
    {
        switch (constant)
        {
            case null: _writer.Byte((byte)ConstantCode.None); break;
            case bool value: _writer.Byte((byte)ConstantCode.Bool); _writer.Bool(value); break;
            case char value: _writer.Byte((byte)ConstantCode.Char); _writer.Char(value); break;
            case sbyte value: _writer.Byte((byte)ConstantCode.SByte); _writer.Long(value); break;
            case byte value: _writer.Byte((byte)ConstantCode.Byte); _writer.Long(value); break;
            case short value: _writer.Byte((byte)ConstantCode.Short); _writer.Long(value); break;
            case ushort value: _writer.Byte((byte)ConstantCode.UShort); _writer.Long(value); break;
            case int value: _writer.Byte((byte)ConstantCode.Int); _writer.Long(value); break;
            case uint value: _writer.Byte((byte)ConstantCode.UInt); _writer.Long(value); break;
            case long value: _writer.Byte((byte)ConstantCode.Long); _writer.Long(value); break;
            case ulong value: _writer.Byte((byte)ConstantCode.ULong); _writer.ULong(value); break;
            case float value: _writer.Byte((byte)ConstantCode.Single); _writer.Single(value); break;
            case double value: _writer.Byte((byte)ConstantCode.Double); _writer.Double(value); break;
            case string value: _writer.Byte((byte)ConstantCode.String); _writer.String(value); break;
            default: throw new CacheNotSupportedException($"Constant {constant.GetType().Name}.");
        }
    }

    // ── The types of Tq ──────────────────────────────────────────────────────────────

    private void WriteTypeRefs(IReadOnlyList<ITypeRef> types)
    {
        _writer.Int(types.Count);
        foreach (var type in types) WriteTypeRef(type);
    }

    private void WriteTypeRef(ITypeRef? type)
    {
        switch (type)
        {
            case null:
                _writer.Byte((byte)TypeRefCode.None);
                break;

            case StructTypeReference structure:
                _writer.Byte((byte)TypeRefCode.Struct);
                WriteStruct(structure.Struct);
                break;

            case ProtocolTypeReference { Protocol: IDotnetType protocol }:
                _writer.Byte((byte)TypeRefCode.Protocol);
                _writer.Int(TypeId(protocol));
                break;

            case SliceTypeRef slice:
                _writer.Byte((byte)TypeRefCode.Slice);
                WriteTypeRef(slice.Element);
                break;

            case ArrayTypeRef array:
                _writer.Byte((byte)TypeRefCode.Array);
                _writer.Int(array.Length);
                WriteTypeRef(array.Element);
                break;

            case GenericParameterTypeRef generic:
                _writer.Byte((byte)TypeRefCode.GenericParameter);
                if (_typeParameters.TryGetValue(generic.Parameter, out var ofType))
                {
                    _writer.Bool(false);
                    _writer.Int(ofType.Type);
                    _writer.Int(ofType.Index);
                }
                else if (_methodParameters.TryGetValue(generic.Parameter, out var ofMethod))
                {
                    _writer.Bool(true);
                    _writer.Int(ofMethod);
                }
                else throw new CacheNotSupportedException($"Generic parameter {generic.Parameter.Name} of nothing known.");
                break;

            case Tqc.Dotnet.ModuleBuilder.UnsupportedTypeRef unsupported:
                _writer.Byte((byte)TypeRefCode.Unsupported);
                _writer.String(unsupported.Name);
                break;

            case Tqc.Dotnet.ModuleBuilder.DotnetCharacterTypeRef:
                _writer.Byte((byte)TypeRefCode.Character);
                break;

            default: throw new CacheNotSupportedException($"Type {type.GetType().Name}.");
        }
    }

    private void WriteStruct(IStruct structure)
    {
        switch (structure)
        {
            case IDotnetType dotnet:
                _writer.Byte((byte)StructCode.Dotnet);
                _writer.Int(TypeId(dotnet));
                break;

            case PrimitiveStruct primitive when CompilerStd.Types.All.Contains(primitive):
                _writer.Byte((byte)StructCode.Primitive);
                _writer.String(primitive.Name);
                break;

            case GenericInstance instance:
                _writer.Byte((byte)StructCode.Instance);
                WriteStruct(instance.Definition);
                _writer.Int(instance.Arguments.Length);
                foreach (var argument in instance.Arguments) WriteArgument(argument);
                break;

            default: throw new CacheNotSupportedException($"Struct {structure.GetType().Name}.");
        }
    }

    private void WriteArgument(IrExpression argument)
    {
        switch (argument)
        {
            case IrComptimeInt integer:
                _writer.Byte((byte)ArgumentCode.Integer);
                _writer.BigInt(integer.BigInteger);
                break;

            case IrComptimeBool boolean:
                _writer.Byte((byte)ArgumentCode.Boolean);
                _writer.Bool(boolean.Value);
                break;

            default:
                if (TypeExpressions.Raw(argument) is not { } type) throw new CacheNotSupportedException($"Argument {argument.GetType().Name}.");
                _writer.Byte((byte)ArgumentCode.Type);
                WriteTypeRef(type);
                break;
        }
    }
}
