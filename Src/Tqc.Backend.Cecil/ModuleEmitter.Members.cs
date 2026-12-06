using Mono.Cecil;
using Mono.Cecil.Cil;
using Tqc.Core;
using Tqc.Dotnet.ProgramMembers;
using Tqc.IR.Nodes;
using Tqc.IR.ProgramMembers;
using Tqc.IR.ProgramMembers.Primitive;
using Tqc.IR.ProgramMembers.Tq;
using Tqc.IR.References;

namespace Tqc.Backend.Cecil;

internal sealed partial class ModuleEmitter
{
    /// <summary>The type of each property, found once: it is the type of its storage and of its accessors.</summary>
    private readonly Dictionary<TqProperty, TypeReference?> _propertyTypes = new(ReferenceEqualityComparer.Instance);

    // ---- Fields

    private void DeclareFields(Container container)
    {
        foreach (var member in Ordered(container.Members))
        {
            switch (member)
            {
                // `const Names = List(string)` is a name of a type: it exists while compiling, and has no storage.
                case TqField { Value: { } alias } when TypeExpressions.Raw(alias) != null:
                    break;

                case TqField field:
                    DeclareField(container, field);
                    break;

                // The storage of a property whose accessor uses `field` or is automatic. The IR does not declare it.
                case TqProperty { HasBackingField: true } property when PropertyTypeOf(property) is { } type:
                {
                    var backing = new FieldDefinition($"<{property.Name}>k__BackingField",
                        property.IsStatic ? FieldAttributes.Private | FieldAttributes.Static : FieldAttributes.Private, type);
                    container.Type.Fields.Add(backing);
                    _backend.BackingFields[property] = backing;
                    break;
                }
            }
        }
    }

    private TypeReference? PropertyTypeOf(TqProperty property)
    {
        if (_propertyTypes.TryGetValue(property, out var known)) return known;

        // Without a declared type it is the one of the accessors: what the getter returns or the setter takes.
        var expression = property.Type
                         ?? property.GetterFunction?.ReturnType
                         ?? property.SetterFunction?.Parameters?.FirstOrDefault()?.Type
                         ?? (property.Getter as TqFunction)?.ReturnType
                         ?? (property.Setter as TqFunction)?.Parameters?.FirstOrDefault()?.Type;

        TypeReference? type = null;
        if (expression == null) Report($"The type of the property '{property.Name}' is not known", property.SourceLocation);
        else type = MapExpression(expression);

        _propertyTypes[property] = type;
        return type;
    }

    internal static bool IsUntyped(IrExpression expression) =>
        expression is IrReference { Reference: TypeMetaReference { Type: var type } } && ReferenceEquals(type, CompilerStd.Types.AnyType);

    private void DeclareField(Container container, TqField field)
    {
        var std = CompilerStd.Types;
        var isGlobal = container.Struct == null;

        if (container.Struct is { IsInterface: true })
        {
            Report($"The protocol '{container.Struct.Name}' cannot have the field '{field.Name}'", field.SourceLocation);
            return;
        }

        // `const T x` is `let Const(T) x`; `const x = v` is `Const(AnyType)`, with the type taken from the value.
        var typeExpression = field.Type;
        var isConstant = false;
        if (typeExpression is IrReference { Reference: TypeMetaReference { Type: GenericInstance { Arguments: [var inner] } instance } }
            && ReferenceEquals(instance.Definition, std.Const))
        {
            isConstant = true;
            typeExpression = IsUntyped(inner) ? null : inner;
        }

        TypeReference type;
        if (typeExpression != null)
        {
            type = MapExpression(typeExpression);
        }
        else if (field.Value != null && _tq.Types.Get(field.Value) is { } inferred)
        {
            type = MapType(inferred, field.SourceLocation);
        }
        else
        {
            Report($"The type of the field '{field.Name}' is not known", field.SourceLocation);
            return;
        }

        if (type is ByReferenceType)
        {
            Report($"The field '{field.Name}' cannot hold a reference to a value in .NET; only a parameter or a result can", field.SourceLocation);
            type = Core("System.Object");
        }

        // `[N]T` of a public field, if the elements hold no reference, is the memory itself (an `[InlineArray]`, zero from the start); a field that is not public
        // keeps its array, which is made once, so it is `readonly` (an assignment writes the elements into it).
        if (!isConstant && type is ArrayType { Rank: 1 } array)
        {
            var arrayRef = (typeExpression != null ? TypeExpressions.Raw(typeExpression) : field.Value != null ? _tq.Types.Get(field.Value) : null) as ArrayTypeRef;
            if (IsPublic(field.Access) && arrayRef is { Length: > 0 and var arrayLength } && BodyEmitter.IsUnmanaged(array.ElementType))
                type = InlineArrayOf(array.ElementType, arrayLength);
        }

        var attributes = IsPublic(field.Access) ? FieldAttributes.Public : FieldAttributes.Assembly;
        if (!isConstant && !IsPublic(field.Access) && type is ArrayType) attributes |= FieldAttributes.InitOnly;
        if (isGlobal || isConstant || Has(field.Attributes, BuiltinAttribute.Static)) attributes |= FieldAttributes.Static;

        var definition = new FieldDefinition(field.Name, attributes, type);

        var isLiteral = isConstant && TryConstant(field.Value, type, out var constant);
        if (isLiteral)
        {
            TryConstant(field.Value, type, out var literal);
            definition.Attributes |= FieldAttributes.Literal | FieldAttributes.HasDefault;
            definition.Constant = literal;
        }
        else if (isConstant && field.Value == null)
        {
            Report($"The constant '{field.Name}' has no value", field.SourceLocation);
        }
        else if (isConstant && container.Type.HasGenericParameters)
        {
            Report($"The constant '{field.Name}' of the generic struct '{container.Struct?.Name}' must be a literal to be emitted", field.SourceLocation);
        }

        // What a namespace or `@static` field starts with takes code: the type initializer gives it. So does the memory of
        // an array declared without a value.
        else if (definition.IsStatic && (field.Value != null || IsArrayField(field) && type is ArrayType))
        {
            // A constant that is not a literal is `static readonly`.
            if (isConstant) definition.Attributes |= FieldAttributes.InitOnly;

            if (!_staticInitializers.TryGetValue(container.Type, out var pending))
                _staticInitializers[container.Type] = pending = [];
            pending.Add((field, definition));
        }

        // The initial value of an instance field is given by the constructors.
        container.Type.Fields.Add(definition);
        _backend.Definitions[field] = definition;
    }

    /// <summary>The type initializer (`.cctor`) of each type that has static fields that start with a value.</summary>
    private void DeclareStaticInitializers()
    {
        foreach (var (type, pending) in _staticInitializers)
        {
            var initializer = new MethodDefinition(".cctor",
                MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig
                | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName, Core("System.Void"));
            type.Methods.Add(initializer);
            type.IsBeforeFieldInit = false;

            var location = pending[0].Field.SourceLocation;
            _bodies.Add((initializer, il =>
            {
                var emitter = new BodyEmitter(this, new TqConstructor(location) { Parameters = [] }, initializer, il);
                _initializerParts[initializer] = emitter.EmitStaticInitializers(pending);
                il.Emit(OpCodes.Ret);
            }));
        }
    }

    // ---- Functions

    private void DeclareFunctions(Container container)
    {
        foreach (var member in Ordered(container.Members))
        {
            switch (member)
            {
                case TqFunctionGroup group:
                    foreach (var function in group.Functions) DeclareFunction(container, function, null);
                    break;

                case TqFunction function:
                    DeclareFunction(container, function, null);
                    break;

                case TqProperty property when PropertyTypeOf(property) != null:
                    if (property.GetterFunction != null) DeclareFunction(container, property.GetterFunction, property);
                    if (property.SetterFunction != null) DeclareFunction(container, property.SetterFunction, property);
                    break;
            }
        }

        if (container.Struct is not { } structure) return;

        if (structure.IsInterface)
        {
            if (structure.Constructors.Count > 0 || structure.Destructor != null)
                Report($"The protocol '{structure.Name}' cannot have a constructor or a destructor", structure.SourceLocation);
            return;
        }

        foreach (var constructor in structure.Constructors) DeclareFunction(container, constructor, null);

        // A class that declares no constructor can be created without arguments; so can a struct by value whose fields
        // have initial values, because those take code.
        if (structure.Constructors.Count == 0 && (IsClass(structure) || InstanceInitializers(structure).Count > 0) || structure.BaseStruct != null)
            DeclareDefaultConstructor(container, structure);
        if (structure.DeclaresDestructor) DeclareDestructor(container, structure, structure.Destructor);
    }

    private void DeclareFunction(Container container, TqFunction function, TqProperty? accessorOf)
    {
        var structure = container.Struct;
        var isConstructor = function is TqConstructor;
        var isStatic = !isConstructor && (structure == null || function.IsStatic);
        var isInterface = structure is { IsInterface: true };
        // A function without body of a struct by value is not abstract in .NET (it has no inheritance): it has a method in its Ref class.
        var isAbstract = !isStatic && !isConstructor && function.IsAbstract
                         && structure != null && (IsClass(structure) || structure.IsInterface);

        // A static member of a generic type would be called through the type with its arguments, which a call of the namespace form does not give.
        if (isStatic && structure != null && container.Type.HasGenericParameters)
        {
            Report($"The function '{function.Name}' is static in the generic struct '{structure.Name}', which cannot be emitted to .NET yet", function.SourceLocation);
            return;
        }

        var attributes = MethodAttributes.HideBySig | (IsPublic(function.Access) || isInterface ? MethodAttributes.Public : MethodAttributes.Assembly);
        if (isConstructor) attributes |= MethodAttributes.SpecialName | MethodAttributes.RTSpecialName;
        if (accessorOf != null) attributes |= MethodAttributes.SpecialName;

        if (isStatic)
        {
            attributes |= MethodAttributes.Static;
        }
        else if (!isConstructor && (IsClass(structure) || structure.IsInterface))
        {
            if (isAbstract) attributes |= MethodAttributes.Abstract | MethodAttributes.Virtual | MethodAttributes.NewSlot;
            else if (Has(function.Attributes, BuiltinAttribute.Virtual) || isInterface) attributes |= MethodAttributes.Virtual | MethodAttributes.NewSlot;
            else if (Has(function.Attributes, BuiltinAttribute.Override)) attributes |= MethodAttributes.Virtual;
        }

        // What implements a function of a protocol is a public virtual method (final, for a struct by value, which has nothing to override it).
        if (!isStatic && !isConstructor && structure != null && ImplementsProtocolMember(structure, accessorOf?.Name ?? function.Name))
        {
            attributes = (attributes & ~MethodAttributes.MemberAccessMask) | MethodAttributes.Public | MethodAttributes.Virtual;
            if (!IsClass(structure) && !isAbstract) attributes |= MethodAttributes.Final | MethodAttributes.NewSlot;
        }

        var name = isConstructor ? ".ctor" : function.Name;

        // The functions marked `@indexerGet` and `@indexerSet` are the accessors of the indexer `Item` (see DeclareIndexers); they serve `a[i]` from
        // anywhere, so in .NET they are public whatever the access of the function.
        if (accessorOf == null && !isConstructor && !isStatic && Has(function.Attributes, BuiltinAttribute.IndexerGet))
        {
            name = "get_Item";
            attributes = (attributes & ~MethodAttributes.MemberAccessMask) | MethodAttributes.Public | MethodAttributes.SpecialName;
        }
        else if (accessorOf == null && !isConstructor && !isStatic && Has(function.Attributes, BuiltinAttribute.IndexerSet))
        {
            name = "set_Item";
            attributes = (attributes & ~MethodAttributes.MemberAccessMask) | MethodAttributes.Public | MethodAttributes.SpecialName;
        }
        var isSetter = accessorOf != null && ReferenceEquals(function, accessorOf.SetterFunction);

        // The accessors of a property have the signature of the property: `() -> T` and `(T) -> void`.
        var method = new MethodDefinition(name, attributes, Core("System.Void"));

        // The parameters of the type `type` are the generic parameters of the method; the rest of the signature may use them.
        foreach (var parameter in function.Parameters ?? [])
        {
            if (accessorOf != null || !GenericParameterTypeRef.IsTypeParameter(parameter)) continue;

            var generic = new GenericParameter(parameter.Name, method);
            method.GenericParameters.Add(generic);
            GenericParameters[parameter] = generic;
        }

        TypeReference returnType;
        if (accessorOf != null) returnType = isSetter ? Core("System.Void") : PropertyTypeOf(accessorOf)!;
        else if (isConstructor || function.ReturnType == null) returnType = Core("System.Void");
        else returnType = MapSignature(function.ReturnType);
        method.ReturnType = returnType;

        if (accessorOf != null)
        {
            if (isSetter) method.Parameters.Add(new ParameterDefinition("value", ParameterAttributes.None, PropertyTypeOf(accessorOf)!));
        }
        else
        {
            foreach (var parameter in function.Parameters ?? [])
            {
                if (GenericParameterTypeRef.IsTypeParameter(parameter)) continue;
                method.Parameters.Add(new ParameterDefinition(parameter.Name, ParameterAttributes.None, MapSignature(parameter.Type)));
            }
        }

        container.Type.Methods.Add(method);
        _backend.Definitions[function] = method;
        if (isAbstract) return;

        // What C# calls a `readonly` member of a struct: a method of a struct by value that does not write to `this` (`@readonly`, inferred).
        if (!isStatic && !isConstructor && container.Type.IsValueType && function.VirtualAttributes.IsReadOnly) MarkReadOnly(method);

        var owner = $"{container.Type.Name}.{name}";
        if (accessorOf != null && function.Body == null && accessorOf.HasBackingField)
            _bodies.Add((method, il => EmitAutomaticAccessor(il, accessorOf!, isSetter)));
        else if (function.Body != null || isConstructor)
            _bodies.Add((method, il => new BodyEmitter(this, function, method, il).Emit()));
        else
            _bodies.Add((method, il => EmitStub(il, $"Tq: '{owner}' has no body")));
    }

    /// <summary>`IsReadOnlyAttribute`, which C# puts on a `readonly` member of a struct: a caller does not need a defensive copy of what it is called on.</summary>
    private void MarkReadOnly(MethodDefinition method)
    {
        var constructor = _backend.Core.Find("System.Runtime.CompilerServices.IsReadOnlyAttribute")?.Methods
            .FirstOrDefault(candidate => candidate.IsConstructor && !candidate.IsStatic && candidate.Parameters.Count == 0);
        if (constructor != null) method.CustomAttributes.Add(new CustomAttribute(_module.ImportReference(constructor)));
    }

    /// <summary>Whether a member with this name is declared by a protocol that the struct implements.</summary>
    private static bool ImplementsProtocolMember(TqStruct structure, string name) =>
        !structure.IsInterface
        && Ancestry.Reachable(structure, throughBases: false)
            .Any(ancestor => ancestor.Container is IObjectType { IsInterface: true } && ancestor.Container.OwnMembers.Any(member => member.Name == name));

    private void DeclareDefaultConstructor(Container container, TqStruct structure)
    {
        var method = new MethodDefinition(".ctor",
            MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
            Core("System.Void"));
        container.Type.Methods.Add(method);
        _backend.DefaultConstructors[structure] = method;

        // A struct by value has nothing to call first: it is only the initial values.
        if (!IsClass(structure))
        {
            var constructor = new TqConstructor(structure.SourceLocation) { Parameters = [], Owner = structure };
            _bodies.Add((method, il => new BodyEmitter(this, constructor, method, il).Emit()));
            return;
        }

        _bodies.Add((method, il =>
        {
            var baseConstructor = FindBaseConstructor(structure);
            if (baseConstructor == null)
            {
                EmitStub(il, $"Tq: '{structure.Name}' extends something that has no constructor without arguments");
                return;
            }

            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, baseConstructor);
            new BodyEmitter(this, new TqConstructor(structure.SourceLocation) { Parameters = [], Owner = structure }, method, il).EmitInitializers();
            il.Emit(OpCodes.Ret);
        }));
    }

    /// <summary>`let [5]i32 values`: an array has its memory as soon as it exists, with or without a value.</summary>
    internal static bool IsArrayField(TqField field) =>
        field.Value == null && field.Type != null && TypeExpressions.Raw(field.Type) is ArrayTypeRef;

    /// <summary>The instance fields that have an initial value (`let _list = new List(T)()`), in the order they are written.</summary>
    internal List<(TqField Field, FieldDefinition Definition)> InstanceInitializers(TqStruct structure)
    {
        List<(TqField, FieldDefinition)> result = [];
        foreach (var member in structure.Members.Values.OrderBy(member => LocationOf(member)?.span.LineStart ?? 0)
                     .ThenBy(member => LocationOf(member)?.span.ColStart ?? 0))
        {
            if (member is TqField field && (field.Value != null || IsArrayField(field))
                && _backend.Definitions.TryGetValue(field, out var definition)
                && definition is FieldDefinition { IsStatic: false, HasConstant: false } fieldDefinition
                && (field.Value != null || fieldDefinition.FieldType is ArrayType))
                result.Add((field, fieldDefinition));
        }

        return result;
    }

    /// <summary>
    /// A destructor is the `Dispose` of `IDisposable`, which the type implements: that is how .NET calls it, and `destroy` is the only
    /// way Tq does. It is not a finalizer: the garbage collector never calls it. A class that extends one with a destructor overrides
    /// its `Dispose` (it already implements the interface).
    /// </summary>
    private void DeclareDestructor(Container container, TqStruct structure, TqFunction? destructor)
    {
        var overrides = IsClass(structure) && ExtendsDestructor(structure);

        var attributes = MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.Virtual;
        if (!overrides) attributes |= MethodAttributes.NewSlot;
        if (!IsClass(structure)) attributes |= MethodAttributes.Final;

        var method = new MethodDefinition("Dispose", attributes, Core("System.Void"));
        container.Type.Methods.Add(method);
        if (destructor != null) _backend.Definitions[destructor] = method;
        _backend.DisposeMethods[structure] = method;

        if (!overrides) container.Type.Interfaces.Add(new InterfaceImplementation(Core("System.IDisposable")));
        _bodies.Add((method, il =>
        {
            if (destructor != null)
            {
                new BodyEmitter(this, destructor, method, il).Emit();
                return;
            }

            // No destructor is declared: only the fields are destroyed.
            EmitDestructorTail(il, structure, method.DeclaringType);
            il.Emit(OpCodes.Ret);
        }));
    }

    /// <summary>Whether a struct that this one extends has a destructor.</summary>
    private static bool ExtendsDestructor(TqStruct structure)
    {
        var steps = 0;
        for (var current = structure.BaseStruct as TqStruct; current != null && steps++ < 256; current = current.BaseStruct as TqStruct)
        {
            if (current.DeclaresDestructor) return true;
        }

        return false;
    }

    /// <summary>
    /// What a destructor does after its own body: the destructors of the fields that are destroyed with the struct (the last declared first),
    /// then the one of what it extends (a class calls its `Dispose`; a struct by value has it as a field).
    /// </summary>
    internal void EmitDestructorTail(ILProcessor il, TqStruct structure, TypeDefinition type)
    {
        var dispose = DisposeMethod();

        foreach (var field in (structure.DestroyedFields ?? []).Reverse())
        {
            if (!_backend.Definitions.TryGetValue(field, out var definition) || definition is not FieldDefinition fieldDefinition) continue;

            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldflda, Use(fieldDefinition));
            il.Emit(OpCodes.Constrained, fieldDefinition.FieldType);
            il.Emit(OpCodes.Callvirt, dispose);
        }

        // What it extends, if that has a destructor.
        var steps = 0;
        TqStruct? declaring = null;
        for (var current = structure.BaseStruct as TqStruct; current != null && steps++ < 256; current = current.BaseStruct as TqStruct)
        {
            if (!current.DeclaresDestructor) continue;
            declaring = current;
            break;
        }

        if (declaring == null) return;

        if (IsClass(structure))
        {
            if (!_backend.DisposeMethods.TryGetValue(declaring, out var baseDispose)) return;
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, Use(baseDispose));
        }
        else if (_backend.BaseFields.TryGetValue(type.FullName, out var baseField))
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldflda, Use(baseField));
            il.Emit(OpCodes.Constrained, baseField.FieldType);
            il.Emit(OpCodes.Callvirt, dispose);
        }
    }

    /// <summary>`IDisposable.Dispose`, which is what `destroy` calls.</summary>
    internal MethodReference DisposeMethod()
    {
        var type = _backend.Core.Find("System.IDisposable") ?? throw new BackendError("The type 'System.IDisposable' was not found in 'System.Runtime'");
        return _module.ImportReference(type.Methods.First(method => method.Name == "Dispose"));
    }

    /// <summary>The constructor without arguments of what the struct extends; null if there is none to call.</summary>
    internal MethodReference? FindBaseConstructor(TqStruct structure)
    {
        switch (structure.BaseStruct)
        {
            case null:
            case TqStruct { IsInterface: true }:
                var @object = _backend.Core.Find("System.Object");
                var objectConstructor = @object?.Methods.FirstOrDefault(c1 => c1.IsConstructor && !c1.IsStatic && !c1.HasParameters);
                return objectConstructor != null ? _module.ImportReference(objectConstructor) : null;

            case TqStruct tq:
                if (_backend.DefaultConstructors.TryGetValue(tq, out var generated)) return Use(generated);

                var declared = tq.Constructors.FirstOrDefault(c2 => (c2.Parameters?.Length ?? 0) == 0);
                return declared != null && _backend.Definitions.TryGetValue(declared, out var definition) && definition is MethodDefinition method
                    ? Use(method)
                    : null;

            case ErrorStruct:
                return _module.ImportReference(_backend.Runtime.Error.Methods.First(c0 => c0.IsConstructor && !c0.IsStatic && !c0.HasParameters));

            case DotnetClass dotnet:
                TypeDefinition? resolved;
                try { resolved = dotnet.TypeReference.Resolve(); }
                catch (AssemblyResolutionException) { return null; }

                var constructor = resolved?.Methods.FirstOrDefault(c3 => c3.IsConstructor && !c3.IsStatic
                    && !c3.HasParameters && (c3.IsPublic || c3.IsFamily || c3.IsFamilyOrAssembly));
                return constructor != null ? _module.ImportReference(constructor) : null;

            default:
                return null;
        }
    }

    // ---- Properties

    private void DeclareProperties(Container container)
    {
        foreach (var member in Ordered(container.Members))
        {
            if (member is not TqProperty property || PropertyTypeOf(property) is not { } type) continue;

            var definition = new PropertyDefinition(property.Name, PropertyAttributes.None, type) { HasThis = !property.IsStatic };
            definition.GetMethod = AccessorOf(property, property.GetterFunction ?? property.Getter, container.Type, "getter");
            definition.SetMethod = AccessorOf(property, property.SetterFunction ?? property.Setter, container.Type, "setter");

            container.Type.Properties.Add(definition);
            _backend.Definitions[property] = definition;
        }
    }

    /// <summary>
    /// The functions marked `@indexerGet` (the indices are the parameters) and `@indexerSet` (the indices, then the value) of a
    /// struct are the accessors of properties named `Item`, which is what a .NET language sees as `a[i]`. A setter goes with the
    /// getter that has the same indices; the struct is given the `DefaultMember("Item")` that C# looks for.
    /// </summary>
    private void DeclareIndexers(Container container)
    {
        if (container.Struct == null || container.Struct.IsInterface) return;

        List<MethodDefinition> getters = [], setters = [];
        foreach (var member in Ordered(container.Members))
        {
            IEnumerable<TqFunction> functions = member switch
            {
                TqFunctionGroup group => group.Functions,
                TqFunction function => [function],
                _ => [],
            };

            foreach (var function in functions)
            {
                if (!_backend.Definitions.TryGetValue(function, out var definition) || definition is not MethodDefinition method || method.IsStatic) continue;
                if (Has(function.Attributes, BuiltinAttribute.IndexerGet)) getters.Add(method);
                else if (Has(function.Attributes, BuiltinAttribute.IndexerSet)) setters.Add(method);
            }
        }

        if (getters.Count + setters.Count == 0) return;

        static bool SameIndices(MethodDefinition getter, MethodDefinition setter) =>
            setter.Parameters.Count == getter.Parameters.Count + 1
            && getter.Parameters.Select(parameter => parameter.ParameterType.FullName)
                .SequenceEqual(setter.Parameters.Take(getter.Parameters.Count).Select(parameter => parameter.ParameterType.FullName));

        var paired = new HashSet<MethodDefinition>();
        foreach (var getter in getters)
        {
            var property = new PropertyDefinition("Item", PropertyAttributes.None, getter.ReturnType) { HasThis = true, GetMethod = getter };
            foreach (var parameter in getter.Parameters)
                property.Parameters.Add(new ParameterDefinition(parameter.Name, ParameterAttributes.None, parameter.ParameterType));

            var setter = setters.FirstOrDefault(candidate => !paired.Contains(candidate) && SameIndices(getter, candidate));
            if (setter != null)
            {
                property.SetMethod = setter;
                paired.Add(setter);
            }

            container.Type.Properties.Add(property);
        }

        foreach (var setter in setters.Where(setter => !paired.Contains(setter)))
        {
            if (setter.Parameters.Count < 2)
            {
                Report($"The indexer '@indexerSet' of '{container.Struct.Name}' needs the indices and the value", container.Struct.SourceLocation);
                continue;
            }

            var property = new PropertyDefinition("Item", PropertyAttributes.None, setter.Parameters[^1].ParameterType) { HasThis = true, SetMethod = setter };
            foreach (var parameter in setter.Parameters.Take(setter.Parameters.Count - 1))
                property.Parameters.Add(new ParameterDefinition(parameter.Name, ParameterAttributes.None, parameter.ParameterType));
            container.Type.Properties.Add(property);
        }

        var defaultMember = _backend.Core.Find("System.Reflection.DefaultMemberAttribute")?.Methods
            .FirstOrDefault(candidate => candidate.IsConstructor && !candidate.IsStatic && candidate.Parameters.Count == 1);
        if (defaultMember == null) return;

        var attribute = new CustomAttribute(_module.ImportReference(defaultMember));
        attribute.ConstructorArguments.Add(new CustomAttributeArgument(Core("System.String"), "Item"));
        container.Type.CustomAttributes.Add(attribute);
    }

    /// <summary>The method that reads or writes the property: its own accessor, or the function that `get = f` names.</summary>
    private MethodDefinition? AccessorOf(TqProperty property, IFunction? function, TypeDefinition owner, string role)
    {
        if (function == null) return null;

        if (function is TqFunction tq && _backend.Definitions.TryGetValue(tq, out var definition)
            && definition is MethodDefinition method && method.DeclaringType == owner)
            return method;

        Report($"The {role} of '{property.Name}' is not a function of the same type, which .NET does not allow for a property",
            property.SourceLocation);
        return null;
    }

    // ---- Bodies

    /// <summary>The body of a function is not translated yet: it throws, so that running it is not mistaken for working.</summary>
    internal void EmitStub(ILProcessor il, string message)
    {
        var exception = _backend.Core.Find("System.NotImplementedException")
                        ?? throw new BackendError("The type 'System.NotImplementedException' was not found");
        var constructor = exception.Methods.First(method => method.IsConstructor && !method.IsStatic
            && method.Parameters is [{ ParameterType.FullName: "System.String" }]);

        il.Emit(OpCodes.Ldstr, message);
        il.Emit(OpCodes.Newobj, _module.ImportReference(constructor));
        il.Emit(OpCodes.Throw);
    }

    /// <summary>The constructor of an exception of the runtime that takes a message.</summary>
    internal MethodReference ExceptionConstructor(string typeName)
    {
        var exception = _backend.Core.Find(typeName) ?? throw new BackendError($"The type '{typeName}' was not found");
        return _module.ImportReference(exception.Methods.First(method => method.IsConstructor && !method.IsStatic
            && method.Parameters is [{ ParameterType.FullName: "System.String" }]));
    }

    /// <summary>`get;` and `set;`: reads and writes the storage of the property.</summary>
    private void EmitAutomaticAccessor(ILProcessor il, TqProperty property, bool isSetter)
    {
        var storage = Use(_backend.BackingFields[property]);

        if (property.IsStatic)
        {
            if (isSetter)
            {
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Stsfld, storage);
            }
            else
            {
                il.Emit(OpCodes.Ldsfld, storage);
            }

            il.Emit(OpCodes.Ret);
            return;
        }

        il.Emit(OpCodes.Ldarg_0);
        if (isSetter)
        {
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Stfld, storage);
        }
        else
        {
            il.Emit(OpCodes.Ldfld, storage);
        }

        il.Emit(OpCodes.Ret);
    }

    // ---- Entry point

    /// <summary>
    /// `main` of the root module is the entry point. It is called by `EntryPoint.Main(string[])` (a class of its own at the top), which the runtime
    /// starts; what `main` returns (a `!void` is a `Tq.Failable`) is dropped until errors are handled.
    /// </summary>
    private void DeclareEntryPoint()
    {
        IEnumerable<TqFunction> candidates = [];
        if (_tq.RootNamespace.Members.TryGetValue("main", out var found))
        {
            candidates = found switch
            {
                TqFunctionGroup group => group.Functions,
                TqFunction function => [function],
                _ => [],
            };
        }

        var main = candidates.FirstOrDefault(function => function.Parameters?.Length == 1)
                   ?? candidates.FirstOrDefault(function => (function.Parameters?.Length ?? 0) == 0);
        if (main == null)
        {
            Report($"The module '{_name}' is the root of the project and needs a function 'main', with no parameters or with '[]string'");
            return;
        }

        if (!_backend.Definitions.TryGetValue(main, out var definition) || definition is not MethodDefinition method) return;

        var takesArguments = main.Parameters?.Length == 1;
        GenericInstanceType? argumentsType = null;
        if (takesArguments && !(IsSlice(method.Parameters[0].ParameterType, out argumentsType)
                                && argumentsType.GenericArguments[0].FullName == "System.String"))
        {
            Report("The parameter of 'main' must be '[]string'", main.SourceLocation);
            return;
        }

        var entry = new MethodDefinition("Main", MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
            Core("System.Void"));
        entry.Parameters.Add(new ParameterDefinition("args", ParameterAttributes.None, new ArrayType(Core("System.String"))));

        var il = entry.Body.GetILProcessor();
        if (takesArguments)
        {
            // `[]string` is a `Slice<string>` over the array of `Main`.
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Newobj, SliceMember(argumentsType!, ".ctor", 1, candidate => candidate.Parameters[0].ParameterType is ArrayType));
        }
        il.Emit(OpCodes.Call, method);
        if (method.ReturnType.FullName != "System.Void") il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ret);

        var type = new TypeDefinition("", "EntryPoint",
            TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            Core("System.Object"));
        type.Methods.Add(entry);
        _module.Types.Add(type);
        _assembly.EntryPoint = entry;
    }
}
