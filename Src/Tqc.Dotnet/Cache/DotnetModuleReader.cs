using System.Collections.Immutable;
using Mono.Cecil;
using Tqc.Dotnet.ModuleBuilder;
using Tqc.Dotnet.ProgramMembers;
using Tqc.IR;
using Tqc.IR.Nodes;
using Tqc.IR.ProgramMembers;
using Tqc.IR.ProgramMembers.Primitive;
using Tqc.IR.ProgramMembers.Tq;
using Tqc.IR.References;

namespace Tqc.Dotnet.Cache;

/// <summary>
/// Reads what <see cref="DotnetModuleWriter"/> wrote. The types are made first, empty, then the namespaces and what each type
/// has. The assemblies are not opened: <see cref="DotnetModule.Assemblies"/> opens them when someone needs them.
/// </summary>
internal sealed class DotnetModuleReader
{
    private readonly CacheReader _reader;
    private readonly CecilCodec.Context _cecil;
    private readonly List<IDotnetType> _types = [];
    private readonly List<TqParameter[]> _typeParameters = [];
    private readonly List<DotnetMethod> _methods = [];
    private readonly List<TqParameter> _methodParameters = [];

    private DotnetModuleReader(CacheReader reader, CecilCodec.Context cecil)
    {
        _reader = reader;
        _cecil = cecil;
    }

    /// <summary>The names of the assemblies of the module and where they were, for the key of the cache to be made without reading it.</summary>
    public static (AssemblyNameReference Name, string Path)[] ReadAssemblies(CacheReader reader)
    {
        var assemblies = new (AssemblyNameReference, string)[reader.Int()];
        for (var i = 0; i < assemblies.Length; i++)
            assemblies[i] = (CecilCodec.ReadAssemblyName(reader), reader.RequiredString());
        return assemblies;
    }

    public static DotnetModule Read(BinaryReader input, ModuleDefinition holder, Func<string[], AssemblyDefinition[]> loadAssemblies)
    {
        var reader = new CacheReader(input);
        var assemblies = ReadAssemblies(reader);

        var self = new DotnetModuleReader(reader, new CecilCodec.Context(holder));
        var module = self.ReadModule(assemblies, loadAssemblies);
        return module;
    }

    private DotnetModule ReadModule((AssemblyNameReference Name, string Path)[] assemblies, Func<string[], AssemblyDefinition[]> loadAssemblies)
    {
        var count = _reader.Int();
        for (var i = 0; i < count; i++) ReadShell();

        var root = ReadNamespace();

        for (var i = 0; i < count; i++) ReadBody(_types[i]);

        var paths = assemblies.Select(assembly => assembly.Path).ToArray();
        return new DotnetModule { RootNamespace = root, AssemblyLoader = () => loadAssemblies(paths) };
    }

    // ── The types ────────────────────────────────────────────────────────────────────

    private void ReadShell()
    {
        var code = (TypeCode)_reader.Byte();
        var name = _reader.RequiredString();
        var reference = CecilCodec.ReadType(_reader, _cecil);

        var parameters = MemberReferenceFactory.TypeParametersNamed(Enumerable.Range(0, _reader.Int()).Select(_ => _reader.RequiredString()));
        var isAbstract = _reader.Bool();
        var isFinal = _reader.Bool();
        var traits = new TypeTraits(isAbstract, isFinal);

        IDotnetType type = code switch
        {
            TypeCode.StaticClass => new DotnetStaticClass(reference, name),
            TypeCode.Class => new DotnetClass(reference, name) { Parameters = parameters, Traits = traits },
            TypeCode.Delegate => new DotnetDelegate(reference, name) { Parameters = parameters, Traits = traits },
            TypeCode.Struct => new DotnetStruct(reference, name) { Parameters = parameters, Traits = traits },
            TypeCode.Enum => new DotnetEnum(reference, name) { Traits = traits },
            TypeCode.Interface => new DotnetInterface(reference, name) { Traits = traits },
            TypeCode.GenericInterface => new DotnetGenericInterface(reference, name) { Parameters = parameters, Traits = traits },
            _ => throw new InvalidDataException("Unknown type."),
        };

        _types.Add(type);
        _typeParameters.Add(parameters);
    }

    private void ReadBody(IDotnetType type)
    {
        switch (type)
        {
            case DotnetStaticClass staticClass:
                staticClass.Members = ReadMembers() ?? ImmutableDictionary<string, IMember>.Empty;
                staticClass.NestedStaticClasses = ReadTypeTable() ?? ImmutableDictionary<string, DotnetStaticClass>.Empty;
                break;

            case DotnetClass @class:
                @class.BaseType = ReadTypeRef();
                @class.Implements = ReadTypeRefs();
                @class.Members = ReadMembers()!;
                break;

            case DotnetStruct structure:
                structure.ObjectType = ReadTypeRef();
                structure.Implements = ReadTypeRefs();
                structure.Members = ReadMembers();
                break;

            case DotnetEnum enumeration:
                enumeration.ObjectType = ReadTypeRef();
                enumeration.Members = ReadMembers();
                break;

            case DotnetInterface @interface:
                @interface.ObjectType = ReadTypeRef();
                @interface.ParentInterfaces = ReadTypeRefs();
                @interface.Members = ReadMembers();
                break;

            default: throw new InvalidDataException("Unknown type.");
        }
    }

    private IDotnetType TypeAt(int id) => id >= 0 && id < _types.Count ? _types[id] : throw new InvalidDataException("Unknown type.");

    private ImmutableDictionary<string, DotnetStaticClass>? ReadTypeTable()
    {
        var count = _reader.Int();
        if (count < 0) return null;

        var table = ImmutableDictionary.CreateBuilder<string, DotnetStaticClass>();
        for (var i = 0; i < count; i++)
        {
            var name = _reader.RequiredString();
            table.Add(name, (DotnetStaticClass)TypeAt(_reader.Int()));
        }
        return table.ToImmutable();
    }

    // ── The namespaces ───────────────────────────────────────────────────────────────

    private DotnetNamespace ReadNamespace()
    {
        var name = _reader.RequiredString();

        var namespaces = ImmutableDictionary.CreateBuilder<string, INamespace>();
        for (var count = _reader.Int(); count > 0; count--)
        {
            var childName = _reader.RequiredString();
            namespaces.Add(childName, _reader.Bool() ? (DotnetStaticClass)TypeAt(_reader.Int()) : ReadNamespace());
        }

        var types = ImmutableDictionary.CreateBuilder<string, IDotnetType>();
        for (var count = _reader.Int(); count > 0; count--)
        {
            var typeName = _reader.RequiredString();
            types.Add(typeName, TypeAt(_reader.Int()));
        }

        return new DotnetNamespace(name) { Namespaces = namespaces.ToImmutable(), Types = types.ToImmutable() };
    }

    // ── The members ──────────────────────────────────────────────────────────────────

    private ImmutableDictionary<string, IMember>? ReadMembers()
    {
        var count = _reader.Int();
        if (count < 0) return null;

        var members = ImmutableDictionary.CreateBuilder<string, IMember>();
        for (var i = 0; i < count; i++)
        {
            var key = _reader.RequiredString();
            IMember member = (MemberCode)_reader.Byte() switch
            {
                MemberCode.Field => ReadField(),
                MemberCode.Property => ReadProperty(),
                MemberCode.Event => new DotnetEvent(_reader.RequiredString(), ReadTypeRef()!, ReadMethod(), ReadMethod()),
                MemberCode.MethodGroup => ReadMethodGroup(),
                MemberCode.Type => (IMember)TypeAt(_reader.Int()),
                _ => throw new InvalidDataException("Unknown member."),
            };
            members.Add(key, member);
        }
        return members.ToImmutable();
    }

    private DotnetMethodGroup ReadMethodGroup()
    {
        var group = new DotnetMethodGroup(_reader.RequiredString());

        var methods = ImmutableArray.CreateBuilder<DotnetMethod>();
        for (var count = _reader.Int(); count > 0; count--) methods.Add(ReadMethod() ?? throw new InvalidDataException("A method was expected."));
        group.Methods = methods.ToImmutable();

        var extensions = ImmutableArray.CreateBuilder<DotnetMethod>();
        for (var count = _reader.Int(); count > 0; count--) extensions.Add(ReadMethod() ?? throw new InvalidDataException("A method was expected."));
        group.Extensions = extensions.ToImmutable();

        return group;
    }

    private DotnetField ReadField()
    {
        var name = _reader.RequiredString();
        var type = ReadTypeRef()!;
        var reference = CecilCodec.ReadField(_reader, _cecil);
        var isStatic = _reader.Bool();
        var isConstant = _reader.Bool();
        return new DotnetField(name, type, reference, isStatic, isConstant, ReadConstant());
    }

    private DotnetProperty ReadProperty()
    {
        var name = _reader.RequiredString();
        var type = ReadTypeRef()!;
        var indexParameters = ReadTypeRefs();

        var getter = _reader.Bool() ? CecilCodec.ReadMethod(_reader, _cecil) : null;
        var setter = _reader.Bool() ? CecilCodec.ReadMethod(_reader, _cecil) : null;

        return new DotnetProperty(name, type, indexParameters, getter, setter, ReadMethod(), ReadMethod());
    }

    /// <summary>A method as it was found first, or one of those, by its number.</summary>
    private DotnetMethod? ReadMethod()
    {
        var code = _reader.Int();
        if (code == 0) return null;
        if (code >= 2) return code - 2 < _methods.Count ? _methods[code - 2] : throw new InvalidDataException("Unknown method.");

        var name = _reader.RequiredString();

        var typeParameters = MemberReferenceFactory.TypeParametersNamed(Enumerable.Range(0, _reader.Int()).Select(_ => _reader.RequiredString()));
        _methodParameters.AddRange(typeParameters);

        var returnType = ReadTypeRef();
        var parameterTypes = ReadTypeRefs();
        var reference = CecilCodec.ReadMethod(_reader, _cecil);

        var isExtension = _reader.Bool();
        var traits = new MethodTraits(_reader.Bool(), _reader.Bool(), _reader.Bool());

        var method = new DotnetMethod(name, returnType, parameterTypes, reference, typeParameters, isExtension) { Traits = traits };
        _methods.Add(method);
        return method;
    }

    private object? ReadConstant() => (ConstantCode)_reader.Byte() switch
    {
        ConstantCode.None => null,
        ConstantCode.Bool => _reader.Bool(),
        ConstantCode.Char => _reader.Char(),
        ConstantCode.SByte => (sbyte)_reader.Long(),
        ConstantCode.Byte => (byte)_reader.Long(),
        ConstantCode.Short => (short)_reader.Long(),
        ConstantCode.UShort => (ushort)_reader.Long(),
        ConstantCode.Int => (int)_reader.Long(),
        ConstantCode.UInt => (uint)_reader.Long(),
        ConstantCode.Long => _reader.Long(),
        ConstantCode.ULong => _reader.ULong(),
        ConstantCode.Single => _reader.Single(),
        ConstantCode.Double => _reader.Double(),
        ConstantCode.String => _reader.String(),
        _ => throw new InvalidDataException("Unknown constant."),
    };

    // ── The types of Tq ──────────────────────────────────────────────────────────────

    private IReadOnlyList<ITypeRef> ReadTypeRefs()
    {
        var types = new ITypeRef[_reader.Int()];
        for (var i = 0; i < types.Length; i++) types[i] = ReadTypeRef() ?? throw new InvalidDataException("A type was expected.");
        return types;
    }

    private ITypeRef? ReadTypeRef() => (TypeRefCode)_reader.Byte() switch
    {
        TypeRefCode.None => null,
        TypeRefCode.Struct => new StructTypeReference(ReadStruct()),
        TypeRefCode.Protocol => new ProtocolTypeReference((IProtocol)TypeAt(_reader.Int())),
        TypeRefCode.Slice => new SliceTypeRef(ReadTypeRef() ?? throw new InvalidDataException("A type was expected.")),
        TypeRefCode.Array => ReadArray(),
        TypeRefCode.GenericParameter => ReadGenericParameter(),
        TypeRefCode.Unsupported => new UnsupportedTypeRef(_reader.RequiredString()),
        TypeRefCode.Character => new DotnetCharacterTypeRef(),
        _ => throw new InvalidDataException("Unknown type."),
    };

    private ArrayTypeRef ReadArray()
    {
        var length = _reader.Int();
        return new ArrayTypeRef(length, ReadTypeRef() ?? throw new InvalidDataException("A type was expected."));
    }

    private GenericParameterTypeRef ReadGenericParameter()
    {
        if (!_reader.Bool())
        {
            var type = _reader.Int();
            var index = _reader.Int();
            return new GenericParameterTypeRef(_typeParameters[type][index]);
        }

        return new GenericParameterTypeRef(_methodParameters[_reader.Int()]);
    }

    private IStruct ReadStruct()
    {
        switch ((StructCode)_reader.Byte())
        {
            case StructCode.Dotnet:
                return (IStruct)TypeAt(_reader.Int());

            case StructCode.Primitive:
            {
                var name = _reader.RequiredString();
                return (IStruct)CompilerStd.Types.All.First(member => member.Name == name);
            }

            case StructCode.Instance:
            {
                var definition = ReadStruct();
                var arguments = new IrExpression[_reader.Int()];
                for (var i = 0; i < arguments.Length; i++) arguments[i] = ReadArgument();
                return GenericInstanceTable.Shared.GetOrAdd(definition, [.. arguments]);
            }

            default: throw new InvalidDataException("Unknown struct.");
        }
    }

    private IrExpression ReadArgument() => (ArgumentCode)_reader.Byte() switch
    {
        ArgumentCode.Integer => new IrComptimeInt(default, _reader.BigInt()),
        ArgumentCode.Boolean => new IrComptimeBool(default, _reader.Bool()),
        ArgumentCode.Type => TypeExpressions.Of(ReadTypeRef() ?? throw new InvalidDataException("A type was expected."), default)
            ?? throw new InvalidDataException("A type that cannot be an argument."),
        _ => throw new InvalidDataException("Unknown argument."),
    };
}
