using System.Numerics;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Tqc.Core;
using Tqc.Dotnet.ModuleBuilder;
using Tqc.Dotnet.ProgramMembers;
using Tqc.IR.Nodes;
using Tqc.IR.ProgramMembers;
using Tqc.IR.ProgramMembers.Primitive;
using Tqc.IR.ProgramMembers.Tq;
using Tqc.IR.References;
using FieldReference = Mono.Cecil.FieldReference;

namespace Tqc.Backend.Cecil;

/// <summary>
/// Emits one module. The work is done in stages, because each one needs everything of the one before to exist: types,
/// then what they extend, fields, functions, properties and last the bodies.
/// </summary>
internal sealed partial class ModuleEmitter
{
    private readonly CecilBackend _backend;
    private readonly TqModule _tq;
    private readonly string _name;
    private readonly bool _isEntry;
    private readonly AssemblyDefinition _assembly;
    private readonly ModuleDefinition _module;

    /// <summary>The members of a type (or of the static class of a namespace) that are emitted into it.</summary>
    private sealed record Container(TypeDefinition Type, string Namespace, IReadOnlyList<IMember> Members, TqStruct? Struct);

    /// <summary>
    /// The `T` of `func f(type T, ...)`: a generic parameter of the .NET method. The types are not parameters at run
    /// time; the call gives them as the type arguments of the method.
    /// </summary>
    internal readonly Dictionary<TqParameter, GenericParameter> GenericParameters = new(ReferenceEqualityComparer.Instance);

    private readonly List<Container> _containers = [];
    private readonly List<(MethodDefinition Method, Action<ILProcessor> Emit)> _bodies = [];

    /// <summary>The static fields that start with a value, by type: the type initializer sets them.</summary>
    private readonly Dictionary<TypeDefinition, List<(TqField Field, FieldDefinition Definition)>> _staticInitializers = [];

    public ModuleEmitter(CecilBackend backend, TqModule tq, string name, bool isEntry)
    {
        _backend = backend;
        _tq = tq;
        _name = name;
        _isEntry = isEntry;

        _assembly = AssemblyDefinition.CreateAssembly(
            new AssemblyNameDefinition(name, new Version(1, 0, 0, 0)),
            name + ".dll",
            new ModuleParameters
            {
                Kind = isEntry ? ModuleKind.Console : ModuleKind.Dll,
                Runtime = TargetRuntime.Net_4_0,
                AssemblyResolver = new RuntimeResolver(backend),
            });
        _module = _assembly.MainModule;
    }

    /// <summary>The `DebuggableAttribute` of the assembly. Left out when the dotnet modules do not have it.</summary>
    private void MarkDebuggable()
    {
        const int Default = 1, DisableOptimizations = 256;

        var type = _backend.Core.Find("System.Diagnostics.DebuggableAttribute");
        var modes = type?.NestedTypes.FirstOrDefault(nested => nested.Name == "DebuggingModes");
        var constructor = type?.Methods.FirstOrDefault(candidate =>
            candidate.IsConstructor && !candidate.IsStatic && candidate.Parameters.Count == 1 && candidate.Parameters[0].ParameterType.Name == "DebuggingModes");
        if (modes == null || constructor == null) return;

        var attribute = new CustomAttribute(_module.ImportReference(constructor));
        attribute.ConstructorArguments.Add(new CustomAttributeArgument(_module.ImportReference(modes), Default | DisableOptimizations));
        _assembly.CustomAttributes.Add(attribute);
    }

    public AssemblyDefinition Emit()
    {
        // Needed by everything below; fails with a message when the build has no dotnet runtime.
        _ = Core("System.Object");
        _ = _backend.Runtime;
        if (_backend.Debuggable) MarkDebuggable();

        DeclareNamespace(_tq.RootNamespace, _name, "", null);
        FindHierarchy();
        DeclareRefInterfaces();
        foreach (var container in _containers) DeclareBases(container);
        foreach (var container in _containers) DeclareFields(container);
        foreach (var container in _containers) DeclareBaseField(container);
        foreach (var container in _containers) DeclareFunctions(container);
        ShapeFunctions();
        foreach (var container in _containers) DeclareProperties(container);
        foreach (var container in _containers) DeclareIndexers(container);
        DeclareRefMembers();
        DeclareStaticInitializers();

        foreach (var (method, emit) in _bodies) emit(method.Body.GetILProcessor());
        OrderStaticInitializers();

        if (_isEntry) DeclareEntryPoint();
        return _assembly;
    }

    // ---- Helpers

    internal CecilBackend Backend => _backend;

    private readonly Dictionary<string, Document?> _documents = [];

    /// <summary>
    /// The source file of the debug information: its full path and the SHA-256 of its text, which the debugger uses to know that the file it
    /// shows is the one that was compiled. Null for a location that is not a file.
    /// </summary>
    internal Document? DocumentFor(string path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        if (_documents.TryGetValue(path, out var known)) return known;

        Document? document = null;
        try
        {
            var full = Path.GetFullPath(path);
            document = new Document(full) { Type = DocumentType.Text, HashAlgorithm = DocumentHashAlgorithm.SHA256 };
            if (File.Exists(full)) document.Hash = System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(full));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            document = null;
        }

        _documents[path] = document;
        return document;
    }

    internal ModuleDefinition Module => _module;
    internal TqModule Tq => _tq;

    internal void Report(string message, SourceLocation? location = null) =>
        _backend.Diagnostics.ReportError(new BackendError(message, location));

    internal TypeReference Core(string fullName) => _backend.Core.Require(_module, fullName);

    internal TypeReference Use(TypeDefinition type) => type.Module == _module ? type : _module.ImportReference(type);
    internal MethodReference Use(MethodDefinition method) => method.Module == _module ? method : _module.ImportReference(method);
    internal FieldReference Use(FieldDefinition field) => field.Module == _module ? field : _module.ImportReference(field);

    private static bool Has(IReadOnlyList<TqAttribute> attributes, BuiltinAttribute kind) =>
        attributes.OfType<TqBuiltinAttribute>().Any(attribute => attribute.Kind == kind);

    private static IEnumerable<IMember> Ordered(IEnumerable<IMember> members) =>
        members.OrderBy(member => member.Name, StringComparer.Ordinal);

    /// <summary>`public` is public; the rest (the namespace, the module) is as much as .NET can say: the assembly.</summary>
    private static bool IsPublic(MemberAccess access) => access.Visibility == Visibility.Public;

    private static SourceLocation? LocationOf(IMember member) => member switch
    {
        TqStruct structure => structure.SourceLocation,
        TqTypedef typedef => typedef.SourceLocation,
        TqNamedCase named => named.SourceLocation,
        TqField field => field.SourceLocation,
        TqProperty property => property.SourceLocation,
        TqFunction function => function.SourceLocation,
        TqFunctionGroup group => group.Functions.FirstOrDefault()?.SourceLocation,
        _ => null,
    };

    // ---- Types

    /// <summary>The .NET type for a type written in the IR. Whatever cannot be one is reported, and `object` is used.</summary>
    internal TypeReference MapExpression(IrExpression expression)
    {
        var raw = TypeExpressions.Raw(expression);
        return raw != null ? MapType(raw, expression.location) : Unsupported($"As a type, {Describe(expression)}", expression.location);
    }

    /// <summary>
    /// The type of a parameter or of what a function returns. `[N]T` of unmanaged elements is a value that is passed whole: an `[InlineArray(N)]` struct
    /// (the callee has a copy of its own); any other type is as `MapExpression` gives.
    /// </summary>
    /// <summary>
    /// The type of a parameter. A `*S` that the inference left as a `Ref` is a managed pointer (`ref S`): the callee reaches the struct where it is,
    /// with no object to have it. The other ones are as `MapSignature` gives.
    /// </summary>
    internal TypeReference MapParameter(TqParameter parameter)
    {
        if (parameter.Pointer is { IsBox: false } && ManagedPointerOf(TypeExpressions.Raw(parameter.Type)) is { } pointer) return pointer;
        return MapSignature(parameter.Type);
    }

    /// <summary>`ref S` for `*S` of a struct of Tq; null for any other type.</summary>
    internal TypeReference? ManagedPointerOf(ITypeRef? type) =>
        type is StructTypeReference { Struct: GenericInstance { Arguments: [var only] } instance }
        && ReferenceEquals(instance.Definition, CompilerStd.Types.Ref)
        && MapExpression(only) is { IsValueType: true } value
            ? new ByReferenceType(value)
            : null;

    internal TypeReference MapSignature(IrExpression expression)
    {
        if (TypeExpressions.Raw(expression) is ArrayTypeRef { Length: > 0 and var length } array)
        {
            var element = MapType(array.Element, expression.location);
            if (BodyEmitter.IsUnmanaged(element)) return InlineArrayOf(element, length);
        }

        return MapExpression(expression);
    }

    /// <summary>
    /// The `[InlineArray(N)]` struct of `N` elements of the type: `Tq.Generated.InlineArray_N&lt;T&gt;`, a generic struct that is declared in this module
    /// once for each length (the element type is its argument).
    /// </summary>
    internal TypeReference InlineArrayOf(TypeReference element, int length)
    {
        var key = length.ToString();
        if (!_backend.InlineArrays.TryGetValue(key, out var definition))
        {
            var constructor = _backend.Core.Find("System.Runtime.CompilerServices.InlineArrayAttribute")?.Methods
                .FirstOrDefault(candidate => candidate.IsConstructor && !candidate.IsStatic && candidate.Parameters.Count == 1);
            if (constructor == null) return Unsupported("An array as a parameter (`System.Runtime.CompilerServices.InlineArrayAttribute` was not found)", null);

            definition = new TypeDefinition("Tq.Generated", $"InlineArray_{length}`1",
                TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.SequentialLayout | TypeAttributes.BeforeFieldInit, Core("System.ValueType"));

            var parameter = new GenericParameter("T", definition);
            definition.GenericParameters.Add(parameter);
            definition.Fields.Add(new FieldDefinition("_element0", FieldAttributes.Public, parameter));

            var attribute = new CustomAttribute(_module.ImportReference(constructor));
            attribute.ConstructorArguments.Add(new CustomAttributeArgument(Core("System.Int32"), length));
            definition.CustomAttributes.Add(attribute);

            _module.Types.Add(definition);
            _backend.InlineArrays[key] = definition;
        }

        var instance = new GenericInstanceType(Use(definition));
        instance.GenericArguments.Add(element);
        _backend.InlineArrayInfo[instance.FullName] = (element, length);
        return instance;
    }

    /// <summary>What an expression is, for the messages: the kind of node and what it refers to.</summary>
    internal static string Describe(IrExpression expression) => expression switch
    {
        IrReference { Reference: var reference } => $"the reference '{reference}' ({reference.GetType().Name})",
        IrSliceTypeModifier slice => $"the slice of {Describe(slice.subtype)}",
        IrArrayTypeModifier array => $"the array of {Describe(array.subtype)}",
        _ => $"the expression of the kind {expression.GetType().Name}",
    };

    /// <summary>A .NET type. One with generic parameters (`Span<T>`) is a type constructor, not a type, until it has its arguments.</summary>
    private TypeReference ImportDotnet(TypeReference reference, string name, SourceLocation? location)
    {
        var generic = reference.HasGenericParameters;
        if (!generic)
        {
            try { generic = reference.Resolve()?.HasGenericParameters == true; }
            catch (AssemblyResolutionException) { }
        }

        return generic
            ? Unsupported($"The generic type '{name}' of .NET. It is a type constructor: give it its arguments, as in '{name}(i8)'", location)
            : _module.ImportReference(reference);
    }

    private TypeReference Unsupported(string what, SourceLocation? location)
    {
        Report($"{what} cannot be emitted to .NET yet", location);
        return Core("System.Object");
    }

    internal TypeReference MapType(ITypeRef type, SourceLocation? location)
    {
        switch (type)
        {
            case DotnetCharacterTypeRef: return Core("System.Char");
            case ComptimeIntegerTypeRef: return Core("System.Int32");
            case ComptimeDecimalTypeRef: return Core("System.Double");
            case NullTypeRef: return Core("System.Object");
            // `[]T` is a `Tq.Slice<T>`: managed memory (a `Memory<T>`) or raw memory (pointer and length). `[N]T` is the array itself.
            case SliceTypeRef slice: return SliceOf(MapType(slice.Element, location));
            case ArrayTypeRef array: return new ArrayType(MapType(array.Element, location));
            case GenericParameterTypeRef generic:
                return GenericParameters.TryGetValue(generic.Parameter, out var parameter)
                    ? parameter
                    : Unsupported($"The type parameter '{generic.Parameter.Name}' (it is only a type inside the function that declares it)", location);
            case TypedefTypeReference typedef: return Defined(typedef.Typedef, typedef.Typedef.Name, location);
            case ProtocolTypeReference { Protocol: DotnetInterface dotnetInterface }:
                return _module.ImportReference(dotnetInterface.TypeReference);
            case StructTypeReference { Struct: var structure }: return MapStruct(structure, location);
            default: return Unsupported($"The type '{type}' ({type.GetType().Name})", location);
        }
    }

    internal GenericInstanceType SliceOf(TypeReference element)
    {
        var slice = new GenericInstanceType(_module.ImportReference(_backend.Runtime.Slice));
        slice.GenericArguments.Add(element);
        return slice;
    }

    internal GenericInstanceType RangeOf(TypeReference element)
    {
        var range = new GenericInstanceType(_module.ImportReference(_backend.Runtime.Range));
        range.GenericArguments.Add(element);
        return range;
    }

    /// <summary>The constructor of `Tq.Range&lt;T&gt;` that takes this many values: with an end (3) or without one (2).</summary>
    internal MethodReference RangeConstructor(GenericInstanceType host, int parameters) =>
        BodyEmitter.OnHost(Use(_backend.Runtime.Range.Methods.First(method => method.IsConstructor && method.Parameters.Count == parameters)), host);

    /// <summary>A member of `Tq.Slice&lt;T&gt;` (its constructors, `Part`, `AsArray`, the conversions...) on the instance `host`.</summary>
    internal MethodReference SliceMember(GenericInstanceType host, string name, int parameters, Func<MethodDefinition, bool>? choose = null)
    {
        var method = _backend.Runtime.Slice.Methods.FirstOrDefault(candidate => candidate.Name == name && candidate.Parameters.Count == parameters
                                                                                && (choose == null || choose(candidate)))
                     ?? throw new BackendError($"The method 'Tq.Slice.{name}' was not found in the runtime");

        return BodyEmitter.OnHost(Use(method), host);
    }

    internal FieldReference SliceLength(GenericInstanceType host)
    {
        var field = _backend.Runtime.Slice.Fields.First(candidate => candidate.Name == "Length");
        return new FieldReference(field.Name, _module.ImportReference(field.FieldType), host);
    }

    /// <summary>
    /// A method of a generic type of the runtime (`Memory<T>.Slice`), as a member of the instance `host` (`Memory<int>`).
    /// `firstParameter` tells apart the overloads that have the same number of parameters.
    /// </summary>
    internal MethodReference GenericMember(
        string typeName, GenericInstanceType host, string name, int parameters, Func<ParameterDefinition, bool>? firstParameter = null)
    {
        var type = _backend.Core.Find(typeName) ?? throw new BackendError($"The type '{typeName}' was not found in 'System.Runtime'");
        var method = type.Methods.FirstOrDefault(candidate => candidate.Name == name && candidate.Parameters.Count == parameters
                                                              && (firstParameter == null || firstParameter(candidate.Parameters[0])))
                     ?? throw new BackendError($"The method '{typeName}.{name}' was not found in 'System.Runtime'");

        return BodyEmitter.OnHost(_module.ImportReference(method), host);
    }

    /// <summary>A generic method of a static class of the runtime (`MemoryMarshal.TryGetArray<T>`), with its argument; null if the runtime does not have it.</summary>
    internal MethodReference? GenericMethodOf(string typeName, string name, int parameters, TypeReference argument)
    {
        var method = _backend.Core.Find(typeName)?.Methods.FirstOrDefault(candidate =>
            candidate.Name == name && candidate.Parameters.Count == parameters && candidate.HasGenericParameters);
        if (method == null) return null;

        var instance = new GenericInstanceMethod(_module.ImportReference(method));
        instance.GenericArguments.Add(argument);
        return instance;
    }

    /// <summary>`Tq.Slice<T>`: what a slice is in .NET.</summary>
    internal bool IsSlice(TypeReference? type, out GenericInstanceType slice)
    {
        slice = (type as GenericInstanceType)!;
        return type is GenericInstanceType { ElementType.FullName: var name } && name == _backend.Runtime.SliceName;
    }

    private TypeReference Defined(IMember member, string name, SourceLocation? location)
    {
        if (_backend.Definitions.TryGetValue(member, out var definition) && definition is TypeDefinition type) return Use(type);
        return Unsupported($"The type '{name}'", location);
    }

    private TypeReference MapStruct(IStruct structure, SourceLocation? location)
    {
        var std = CompilerStd.Types;

        switch (structure)
        {
            case TqStruct tq:
            {
                var defined = Defined(tq, tq.Name, location);

                // A generic struct written without arguments is the one the code of the struct itself is in: its own parameters are the arguments.
                if (defined is TypeDefinition { HasGenericParameters: true } open)
                {
                    var self = new GenericInstanceType(open);
                    foreach (var parameter in open.GenericParameters) self.GenericArguments.Add(parameter);
                    return self;
                }

                return defined;
            }
            case DotnetClass dotnetClass: return ImportDotnet(dotnetClass.TypeReference, dotnetClass.Name, location);
            case DotnetStruct dotnetStruct: return ImportDotnet(dotnetStruct.TypeReference, dotnetStruct.Name, location);
            case DotnetEnum dotnetEnum: return ImportDotnet(dotnetEnum.TypeReference, dotnetEnum.Name, location);
            case GenericInstance instance: return MapInstance(instance, location);
        }

        if (ReferenceEquals(structure, std.Bool)) return Core("System.Boolean");
        if (ReferenceEquals(structure, std.Char)) return Core("System.Text.Rune");
        if (ReferenceEquals(structure, std.String)) return Core("System.String");
        if (ReferenceEquals(structure, std.Error)) return _module.ImportReference(_backend.Runtime.Error);

        // `type` is what a generic function is given first; it is a generic argument of the method, not a value.
        if (ReferenceEquals(structure, std.Type))
            return Unsupported("The type 'type' (it exists only while compiling: a parameter of it makes the function generic, and anything else of it is a value that .NET does not have)", location);
        if (ReferenceEquals(structure, std.Void) || ReferenceEquals(structure, std.NoReturn)) return Core("System.Void");

        // `opaque` is only what a pointer points to (`void*`). As the argument of a generic method (`ptrCast(Opaque, i32, p)`), a type is needed
        // for `T*`: a byte, since a pointer is the same address whatever it points to.
        if (ReferenceEquals(structure, std.Opaque)) return Core("System.Byte");

        return Unsupported($"The type '{structure.Name}'", location);
    }

    /// <summary>`i32`, `f64`, `Ref(T)`, `!T`... the pseudotypes and sized numbers of `Std.Types`.</summary>
    private TypeReference MapInstance(GenericInstance instance, SourceLocation? location)
    {
        var std = CompilerStd.Types;
        var definition = instance.Definition;
        var arguments = instance.Arguments;

        // `List(i8)`: a generic type of .NET with its arguments.
        var dotnetDefinition = definition switch
        {
            DotnetClass dotnetClass => dotnetClass.TypeReference,
            DotnetStruct dotnetStruct => dotnetStruct.TypeReference,
            DotnetGenericInterface dotnetInterface => dotnetInterface.TypeReference,
            _ => null,
        };
        if (dotnetDefinition != null)
        {
            var applied = new GenericInstanceType(_module.ImportReference(dotnetDefinition));
            foreach (var argument in arguments)
            {
                var mapped = MapExpression(argument);
                if (mapped is ByReferenceType pointer)
                {
                    // A managed pointer is not a type: it cannot be what a generic type is applied to (a list of them, a field of one).
                    return Unsupported($"'*{pointer.ElementType.Name}' as the argument of '{definition.Name}': it is a pointer to a struct by value that is not abstract nor extended, and has no reference of its own. Make the struct '@abstract', extend it or make it a '@refonly'. That type", location);
                }

                applied.GenericArguments.Add(mapped);
            }
            return applied;
        }

        // `DynamicArray(u32)`: a generic struct of Tq with its arguments.
        if (definition is TqStruct tqDefinition)
        {
            if (!_backend.Definitions.TryGetValue(tqDefinition, out var emitted) || emitted is not TypeDefinition emittedType)
                return Unsupported($"The type '{tqDefinition.Name}'", location);

            var applied = new GenericInstanceType(Use(emittedType));
            foreach (var argument in arguments)
            {
                var mapped = MapExpression(argument);
                if (mapped is ByReferenceType pointer)
                {
                    // A managed pointer is not a type: it cannot be what a generic type is applied to (a list of them, a field of one).
                    return Unsupported($"'*{pointer.ElementType.Name}' as the argument of '{definition.Name}': it is a pointer to a struct by value that is not abstract nor extended, and has no reference of its own. Make the struct '@abstract', extend it or make it a '@refonly'. That type", location);
                }

                applied.GenericArguments.Add(mapped);
            }
            return applied;
        }

        if (ReferenceEquals(definition, std.Integer) && arguments is [IrComptimeBool signed, IrComptimeInt bits])
        {
            var name = (signed.Value, (int)bits.BigInteger) switch
            {
                (true, 8) => "System.SByte",
                (false, 8) => "System.Byte",
                (true, 16) => "System.Int16",
                (false, 16) => "System.UInt16",
                (true, 32) => "System.Int32",
                (false, 32) => "System.UInt32",
                (true, 64) => "System.Int64",
                (false, 64) => "System.UInt64",
                (true, 128) => "System.Int128",
                (false, 128) => "System.UInt128",
                _ => null,
            };
            return name != null ? Core(name) : Unsupported($"The type '{instance.Name}'", location);
        }

        // `Range(T)` is a `Tq.Range<T>`, which only counts with integers.
        if (ReferenceEquals(definition, std.Range) && arguments is [var counted])
        {
            var element = MapExpression(counted);
            return element.FullName is "System.SByte" or "System.Byte" or "System.Int16" or "System.UInt16" or "System.Int32"
                or "System.UInt32" or "System.Int64" or "System.UInt64" or "System.Int128" or "System.UInt128" or "System.IntPtr"
                or "System.UIntPtr"
                ? RangeOf(element)
                : Unsupported($"A range of '{element.Name}' (the type of a range is an integer one)", location);
        }

        // `int` and `uint` are 32 bits and `iptr` and `uptr` the size of a pointer, when compiling to .NET.
        if (ReferenceEquals(definition, std.NaturalInteger) && arguments is [IrComptimeBool natural])
            return Core(natural.Value ? "System.Int32" : "System.UInt32");

        if (ReferenceEquals(definition, std.NativeInteger) && arguments is [IrComptimeBool native])
            return Core(native.Value ? "System.IntPtr" : "System.UIntPtr");

        if (ReferenceEquals(definition, std.Float) && arguments is [IrComptimeInt floatBits])
        {
            return (int)floatBits.BigInteger switch
            {
                16 => Core("System.Half"),
                32 => Core("System.Single"),
                64 => Core("System.Double"),
                _ => Unsupported($"The type '{instance.Name}'", location),
            };
        }

        if (arguments is not [var only]) return Unsupported($"The type '{instance.Name}'", location);

        // `const T` is a `T` that is not assigned.
        if (ReferenceEquals(definition, std.Const)) return MapExpression(only);

        // `*T`: a class is already a reference; a value is a managed pointer, which only parameters and results can be.
        if (ReferenceEquals(definition, std.Ref))
        {
            // `*opaque` is the `object` of .NET (`UnsafePtr(opaque)` is the `void*`).
            if (TypeExpressions.Raw(only) is StructTypeReference { Struct: var opaquePointee } && ReferenceEquals(opaquePointee, std.Opaque))
                return Core("System.Object");

            var referred = MapExpression(only);

            // A struct of a hierarchy is referred to through its interface, which a derived struct also implements.
            if (_backend.RefInterfaces.TryGetValue(RefKey(referred), out var reference)) return NestedOf(reference, referred);
            return referred.IsValueType ? new ByReferenceType(referred) : referred;
        }

        // `UnsafePtr(T)`: `T*`; `UnsafePtr(Opaque)` is `void*`.
        if (ReferenceEquals(definition, std.UnsafePtr))
        {
            var opaque = TypeExpressions.Raw(only) is StructTypeReference { Struct: var pointee } && ReferenceEquals(pointee, std.Opaque);
            return new PointerType(opaque ? Core("System.Void") : MapExpression(only));
        }

        // `?T`: a value needs a wrapper; a reference can be null already.
        if (ReferenceEquals(definition, std.Nullable))
        {
            var value = MapExpression(only);
            if (!value.IsValueType) return value;

            var nullable = new GenericInstanceType(Core("System.Nullable`1"));
            nullable.GenericArguments.Add(value);
            return nullable;
        }

        // `!T`: `Tq.Failable<T>`, or `Tq.Failable` when there is no result.
        if (ReferenceEquals(definition, std.Failable))
        {
            var result = MapExpression(only);
            if (result.FullName == "System.Void") return _module.ImportReference(_backend.Runtime.Failable);

            var failable = new GenericInstanceType(_module.ImportReference(_backend.Runtime.FailableOf));
            failable.GenericArguments.Add(result);
            return failable;
        }

        return Unsupported($"The type '{instance.Name}'", location);
    }

    /// <summary>The value of a literal as the constant of a field of this type; false if it is not one.</summary>
    /// <summary>
    /// A struct is a class when it is `@refonly` or extends one: what is by reference stays by reference below it
    /// (the same rule the type checker uses). Extending an interface does not make it one.
    /// </summary>
    internal static bool IsClass(IStruct structure) => IsClass(structure, []);

    private static bool IsClass(IStruct structure, HashSet<IStruct> visited)
    {
        if (!visited.Add(structure)) return false;

        return structure is IObjectType type
               && (type.IsReference || (type.Base is IStruct baseStruct && IsClass(baseStruct, visited)));
    }

    /// <summary>The integer value of a number, or of a constant of .NET (the value of a case of a .NET enum).</summary>
    internal static bool TryInteger(IrExpression expression, out BigInteger value)
    {
        value = 0;

        switch (expression)
        {
            case IrComptimeInt integer:
                value = integer.BigInteger;
                return true;

            case IrConvert conversion:
                return TryInteger(conversion.Expression, out value);

            case IrReference { Reference: Tqc.IR.References.FieldReference { Field: DotnetField { IsConstant: true, Constant: { } constant } } }
                when constant is not (string or bool or float or double):
                try { value = BigInteger.Parse(Convert.ToString(constant, System.Globalization.CultureInfo.InvariantCulture)!); return true; }
                catch (Exception exception) when (exception is InvalidCastException or FormatException or OverflowException) { return false; }

            default:
                return false;
        }
    }

    private static bool TryConstant(IrExpression? value, TypeReference type, out object? constant)
    {
        constant = null;

        try
        {
            switch (value)
            {
                case IrComptimeBool boolean when type.FullName == "System.Boolean":
                    constant = boolean.Value;
                    return true;

                case IrStringConstant text when type.FullName == "System.String":
                    constant = text.Value;
                    return true;

                case IrComptimeInt integer:
                    constant = ConvertInteger(integer.BigInteger, type.FullName);
                    return constant != null;

                case IrComptimeDecimal number:
                    constant = ConvertDecimal(number.Value, type.FullName);
                    return constant != null && type.FullName is "System.Single" or "System.Double";

                default:
                    return false;
            }
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    /// <summary>The integer as the .NET type; an `OverflowException` (the callers catch it) when it does not fit.</summary>
    private static object? ConvertInteger(BigInteger value, string typeName) => typeName switch
    {
        "System.SByte" => (sbyte)value,
        "System.Byte" => (byte)value,
        "System.Int16" => (short)value,
        "System.UInt16" => (ushort)value,
        "System.Int32" => (int)value,
        "System.UInt32" => (uint)value,
        "System.Int64" => (long)value,
        "System.UInt64" => (ulong)value,
        "System.Single" => (float)value,
        "System.Double" => (double)value,
        _ => null,
    };

    private static object? ConvertDecimal(decimal value, string typeName) => typeName switch
    {
        "System.Single" => (float)value,
        "System.Double" => (double)value,
        _ => null,
    };
}
