using System.Runtime.CompilerServices;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Tqc.IR.ProgramMembers;
using Tqc.IR.ProgramMembers.Primitive;
using Tqc.IR.ProgramMembers.Tq;

namespace Tqc.Backend.Cecil;

/// <summary>
/// A struct by value can extend another one. .NET has no inheritance for value types, so it is built from what it has:
///
/// - A struct that extends another keeps it in a field, `__base`. By value, the code goes through the fields to reach
///   what it inherits (`d.__base.x`).
/// - `*S` of a struct of the hierarchy is a reference to an object of the class `S.Ref`, nested in the struct. The classes
///   extend one another the way the structs do (`D.Ref` extends `B.Ref`), so a reference to the derived struct is a
///   reference to the base one, and `x as *D` is a cast of .NET. A reference is a real reference: it can be a field, be
///   returned, be kept. What it refers to is a struct, and `S.Box`, the concrete class, is how the object is: it has the struct
///   (`allocator.create(S)`, an object that owns it) or only points to it (the `Box` of a variable, which is the variable, in the stack
///   of its function: the compiler does not let the address outlive it).
/// - Each `X.Ref` has the property `ref X Value` (abstract: the `Box` of the struct has it), which is how the fields are read
///   and written with no copy. The `Value` of the class above is overridden by the property `@base_N`, N being the depth of
///   that struct (the root is 0), which gives the `__base` of this one. And each `X.Ref` has a
///   method for each function of X, which calls it on the value; the `@override` of a struct is the override of the
///   method of the class, so a call through a reference reaches the most derived function.
/// </summary>
internal sealed partial class ModuleEmitter
{
    private readonly HashSet<TqStruct> _hierarchy = new(ReferenceEqualityComparer.Instance);

    /// <summary>A struct that is by value (not a class, not an interface).</summary>
    private static bool IsValueStruct(TqStruct structure) => !IsClass(structure) && !structure.IsInterface;

    /// <summary>The structs of this module that extend, or are extended by, another struct by value.</summary>
    private void FindHierarchy()
    {
        foreach (var container in _containers)
        {
            if (container.Struct is not { } structure || !IsValueStruct(structure)) continue;

            // An abstract struct only exists to be referred to, so it always has the reference (`*S` is not a managed pointer: it can be
            // the argument of a generic type, a field, an element of a list).
            // The same goes for any struct by value: `*S` is always a reference that can be kept, never a managed pointer.
            _hierarchy.Add(structure);

            if (structure.BaseStruct is not TqStruct @base || !IsValueStruct(@base)) continue;

            _hierarchy.Add(structure);
            _hierarchy.Add(@base);
        }
    }

    private bool InHierarchy(TqStruct structure) => _hierarchy.Contains(structure);

    /// <summary>What names the `Ref` and `Box` of a type: the name of the struct, with no arguments if it is generic.</summary>
    internal static string RefKey(TypeReference type) => type is GenericInstanceType generic ? generic.ElementType.FullName : type.FullName;

    /// <summary>A type with its own parameters as the arguments (`S&lt;T&gt;` inside `S&lt;T&gt;`); the type itself if it is not generic.</summary>
    internal TypeReference SelfOf(TypeDefinition type)
    {
        if (!type.HasGenericParameters) return Use(type);

        var self = new GenericInstanceType(Use(type));
        foreach (var parameter in type.GenericParameters) self.GenericArguments.Add(parameter);
        return self;
    }

    /// <summary>`Ref` or `Box` of the struct `value`: with its arguments if the struct is generic (`S&lt;i32&gt;.Ref`).</summary>
    internal TypeReference NestedOf(TypeDefinition nested, TypeReference value)
    {
        if (value is not GenericInstanceType generic) return Use(nested);

        var instance = new GenericInstanceType(Use(nested));
        foreach (var argument in generic.GenericArguments) instance.GenericArguments.Add(argument);
        return instance;
    }

    /// <summary>A member of `Ref` or `Box` on the instance `host` of it, if it is generic.</summary>
    internal MethodReference MemberOf(MethodDefinition method, TypeReference host) =>
        host is GenericInstanceType generic ? BodyEmitter.OnHost(Use(method), generic) : Use(method);

    private static FieldReference FieldOn(FieldDefinition field, TypeReference host) =>
        host is GenericInstanceType generic ? new FieldReference(field.Name, field.FieldType, generic) : field;

    private static void CopyGenericParameters(TypeDefinition from, TypeDefinition to)
    {
        foreach (var parameter in from.GenericParameters) to.GenericParameters.Add(new GenericParameter(parameter.Name, to));
    }

    private TqStruct? BaseOf(TqStruct structure) =>
        InHierarchy(structure) && structure.BaseStruct is TqStruct @base && InHierarchy(@base) ? @base : null;

    /// <summary>
    /// The class `Ref` of each struct of the hierarchy (the type of `*S`), and `Box`, the class that has the value. The one
    /// of a struct extends the one of its base.
    /// </summary>
    private void DeclareRefInterfaces()
    {
        var ordered = _containers
            .Where(container => container.Struct != null && InHierarchy(container.Struct))
            .OrderBy(container => Depth(container.Struct!));

        foreach (var container in ordered)
        {
            var structure = container.Struct!;
            var type = container.Type;
            var access = IsPublic(structure.Access) ? TypeAttributes.NestedPublic : TypeAttributes.NestedAssembly;

            TypeReference parent = Core("System.Object");
            if (BaseOf(structure) is { } above) parent = Use(_backend.RefInterfaces[((TypeDefinition)_backend.Definitions[above]).FullName]);

            var reference = new TypeDefinition("", "Ref", access | TypeAttributes.Class | TypeAttributes.Abstract | TypeAttributes.BeforeFieldInit, parent);
            type.NestedTypes.Add(reference);
            CopyGenericParameters(type, reference);
            reference.Methods.Add(NewConstructor(reference, parent));

            var box = new TypeDefinition("", "Box", access | TypeAttributes.Class | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit, SelfOf(reference));
            CopyGenericParameters(type, box);
            type.NestedTypes.Add(box);

            _backend.RefInterfaces[type.FullName] = reference;
            _backend.RefInterfaceNames.Add(reference.FullName);
            _backend.RefBoxes[type.FullName] = box;
        }
    }

    private int Depth(TqStruct structure)
    {
        var depth = 0;
        for (var current = BaseOf(structure); current != null; current = BaseOf(current)) depth++;
        return depth;
    }

    /// <summary>A constructor with no parameters that calls the one of the parent.</summary>
    private MethodDefinition NewConstructor(TypeDefinition type, TypeReference parent)
    {
        var constructor = new MethodDefinition(".ctor",
            MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
            Core("System.Void"));

        MethodReference baseConstructor;
        if (parent is GenericInstanceType { ElementType: TypeDefinition genericDefinition } genericParent)
            baseConstructor = BodyEmitter.OnHost(genericDefinition.Methods.First(method => method.IsConstructor && !method.IsStatic && !method.HasParameters), genericParent);
        else if (parent is TypeDefinition definition)
            baseConstructor = definition.Methods.First(method => method.IsConstructor && !method.IsStatic && !method.HasParameters);
        else
            baseConstructor = _module.ImportReference(_backend.Core.Find("System.Object")!.Methods
                .First(method => method.IsConstructor && !method.IsStatic && !method.HasParameters));

        var il = constructor.Body.GetILProcessor();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, baseConstructor);
        il.Emit(OpCodes.Ret);
        return constructor;
    }

    /// <summary>`__base`, the struct that this one extends.</summary>
    private void DeclareBaseField(Container container)
    {
        if (container.Struct is not { } structure || BaseOf(structure) is not { } @base) return;

        var field = new FieldDefinition("__base", FieldAttributes.Assembly, Use((TypeDefinition)_backend.Definitions[@base]));
        container.Type.Fields.Add(field);
        _backend.BaseFields[container.Type.FullName] = field;
    }

    /// <summary>The functions of the struct that are called on an instance: what the interface lists.</summary>
    private IEnumerable<TqFunction> InstanceFunctions(Container container)
    {
        var all = new List<TqFunction>();
        foreach (var member in Ordered(container.Members))
        {
            switch (member)
            {
                case TqFunctionGroup group: all.AddRange(group.Functions); break;
                case TqFunction function: all.Add(function); break;
                case TqProperty property:
                    if (property.GetterFunction != null) all.Add(property.GetterFunction);
                    if (property.SetterFunction != null) all.Add(property.SetterFunction);
                    break;
            }
        }

        return all.Where(function => function is not TqConstructor
                                     && _backend.Definitions.TryGetValue(function, out var definition)
                                     && definition is MethodDefinition { IsStatic: false, HasGenericParameters: false });
    }

    /// <summary>
    /// The members of the classes: the value of each struct (property `Value`, and `@base_N` for the ones above), a method for each function of the struct, and the
    /// storage of the `Box`.
    /// </summary>
    private void DeclareRefMembers()
    {
        var containers = _containers
            .Where(container => container.Struct != null && InHierarchy(container.Struct))
            .OrderBy(container => Depth(container.Struct!))
            .ToList();

        foreach (var container in containers)
        {
            var structure = container.Struct!;
            var type = container.Type;
            var reference = _backend.RefInterfaces[type.FullName];
            var box = _backend.RefBoxes[type.FullName];
            var referenceSelf = SelfOf(reference);
            var boxSelf = SelfOf(box);

            // The value: a reference to the struct inside the object. The `Box` has it; the classes above it ask this one.
            // It is the property `Value`, of type `ref S`.
            const string valueName = "get_Value";
            var byReference = new ByReferenceType(SelfOf(type));
            var getter = new MethodDefinition(valueName,
                MethodAttributes.Public | MethodAttributes.Abstract | MethodAttributes.Virtual | MethodAttributes.NewSlot
                | MethodAttributes.HideBySig | MethodAttributes.SpecialName,
                byReference);
            reference.Methods.Add(getter);
            reference.Properties.Add(new PropertyDefinition("Value", PropertyAttributes.None, byReference) { GetMethod = getter });
            _backend.RefGetters[type.FullName] = getter;

            // The struct that is extended is the `__base` of this one.
            if (BaseOf(structure) is { } above)
            {
                var aboveType = (TypeDefinition)_backend.Definitions[above];
                // The property `@base_X`, X being the depth of the struct above (the root is 0). It is the `Value` of that
                // struct, so it overrides the `Value` of the class above.
                var aboveReference = new ByReferenceType(Use(aboveType));
                var override_ = new MethodDefinition($"get_@base_{Depth(above)}",
                    MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.NewSlot
                    | MethodAttributes.HideBySig | MethodAttributes.SpecialName, aboveReference);
                override_.Overrides.Add(Use(_backend.RefGetters[aboveType.FullName]));
                var il = override_.Body.GetILProcessor();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Callvirt, getter);
                il.Emit(OpCodes.Ldflda, _backend.BaseFields[type.FullName]);
                il.Emit(OpCodes.Ret);
                reference.Methods.Add(override_);
                reference.Properties.Add(new PropertyDefinition($"base_{Depth(above)}", PropertyAttributes.None, aboveReference) { GetMethod = override_ });
            }

            // A method for each function: it runs the function of the struct on the value. The `@override` of a struct
            // overrides the method of the one above, so what runs through a reference is the most derived one.
            foreach (var function in InstanceFunctions(container))
            {
                var method = (MethodDefinition)_backend.Definitions[function];
                var overridden = Has(function.Attributes, BuiltinAttribute.Override) ? FindOverridden(function, structure) : null;

                var attributes = MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig;
                if (overridden == null) attributes |= MethodAttributes.NewSlot;
                if (method.IsSpecialName) attributes |= MethodAttributes.SpecialName;

                var declared = new MethodDefinition(method.Name, attributes, method.ReturnType);
                foreach (var parameter in method.Parameters)
                    declared.Parameters.Add(new ParameterDefinition(parameter.Name, parameter.Attributes, parameter.ParameterType));
                if (_backend.OutResults.TryGetValue(method, out var outResult)) _backend.OutResults[declared] = outResult;

                var il = declared.Body.GetILProcessor();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Callvirt, MemberOf(getter, referenceSelf));
                for (var i = 0; i < declared.Parameters.Count; i++) il.Emit(OpCodes.Ldarg, declared.Parameters[i]);
                il.Emit(OpCodes.Call, method.DeclaringType.HasGenericParameters ? BodyEmitter.OnHost(Use(method), (GenericInstanceType)SelfOf(type)) : Use(method));
                il.Emit(OpCodes.Ret);

                reference.Methods.Add(declared);
                _backend.RefMethods[function] = declared;
            }

            // The protocols the struct implements: the class has a public method for each of their functions, so `*S` goes where `*Protocol` is
            // (a reference to a protocol is the object itself).
            if (!type.HasGenericParameters)
            {
                foreach (var implemented in type.Interfaces)
                {
                    if (reference.Interfaces.All(existing => existing.InterfaceType.FullName != implemented.InterfaceType.FullName)
                        && Covers(reference, implemented.InterfaceType))
                        reference.Interfaces.Add(new InterfaceImplementation(implemented.InterfaceType));
                }
            }

            // The `Box`: the struct, and the access to it.
            // The struct is in `__value` if the `Box` owns it; otherwise `__pointer` is where it is (a variable of the stack).
            var value = new FieldDefinition("__value", FieldAttributes.Public, SelfOf(type));
            box.Fields.Add(value);
            var pointer = new FieldDefinition("__pointer", FieldAttributes.Public, Core("System.IntPtr"));
            box.Fields.Add(pointer);

            var constructor = new MethodDefinition(".ctor",
                MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
                Core("System.Void"));
            constructor.Parameters.Add(new ParameterDefinition("value", ParameterAttributes.None, SelfOf(type)));
            var body = constructor.Body.GetILProcessor();
            body.Emit(OpCodes.Ldarg_0);
            body.Emit(OpCodes.Call, MemberOf(reference.Methods.First(candidate => candidate.IsConstructor && !candidate.HasParameters), referenceSelf));
            body.Emit(OpCodes.Ldarg_0);
            body.Emit(OpCodes.Ldarg_1);
            body.Emit(OpCodes.Stfld, FieldOn(value, boxSelf));
            body.Emit(OpCodes.Ret);
            box.Methods.Add(constructor);

            // The one of a variable that gets its value later: the struct starts as all zeros.
            var empty = new MethodDefinition(".ctor", constructor.Attributes, Core("System.Void"));
            body = empty.Body.GetILProcessor();
            body.Emit(OpCodes.Ldarg_0);
            body.Emit(OpCodes.Call, MemberOf(reference.Methods.First(candidate => candidate.IsConstructor && !candidate.HasParameters), referenceSelf));
            body.Emit(OpCodes.Ret);
            box.Methods.Add(empty);

            // The one of a variable: it does not have the struct, it points to it.
            var pointing = new MethodDefinition(".ctor", constructor.Attributes, Core("System.Void"));
            pointing.Parameters.Add(new ParameterDefinition("address", ParameterAttributes.None, Core("System.IntPtr")));
            body = pointing.Body.GetILProcessor();
            body.Emit(OpCodes.Ldarg_0);
            body.Emit(OpCodes.Call, MemberOf(reference.Methods.First(candidate => candidate.IsConstructor && !candidate.HasParameters), referenceSelf));
            body.Emit(OpCodes.Ldarg_0);
            body.Emit(OpCodes.Ldarg_1);
            body.Emit(OpCodes.Stfld, FieldOn(pointer, boxSelf));
            body.Emit(OpCodes.Ret);
            box.Methods.Add(pointing);

            // `Value`: the struct that it points to, or the one it has.
            var access = new MethodDefinition(valueName,
                MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.HideBySig
                | MethodAttributes.SpecialName, byReference);
            body = access.Body.GetILProcessor();
            var owns = body.Create(OpCodes.Nop);
            body.Emit(OpCodes.Ldarg_0);
            body.Emit(OpCodes.Ldfld, FieldOn(pointer, boxSelf));
            body.Emit(OpCodes.Brfalse, owns);
            body.Emit(OpCodes.Ldarg_0);
            body.Emit(OpCodes.Ldfld, FieldOn(pointer, boxSelf));
            body.Emit(OpCodes.Ret);
            body.Append(owns);
            body.Emit(OpCodes.Ldarg_0);
            body.Emit(OpCodes.Ldflda, FieldOn(value, boxSelf));
            body.Emit(OpCodes.Ret);
            box.Methods.Add(access);
            box.Properties.Add(new PropertyDefinition("Value", PropertyAttributes.None, byReference) { GetMethod = access });
        }
    }

    /// <summary>Whether the class has a public method for each method of the interface, and of the ones it extends (what implements it by name and signature).</summary>
    private static bool Covers(TypeDefinition reference, TypeReference interfaceType)
    {
        TypeDefinition? definition;
        try { definition = interfaceType.Resolve(); }
        catch (AssemblyResolutionException) { return false; }
        if (definition == null) return false;

        if (!definition.Methods.Where(method => method.IsAbstract).All(required => reference.Methods.Any(candidate =>
                candidate.IsPublic && candidate.IsVirtual && candidate.Name == required.Name
                && candidate.Parameters.Select(parameter => parameter.ParameterType.FullName)
                    .SequenceEqual(required.Parameters.Select(parameter => parameter.ParameterType.FullName)))))
            return false;

        return definition.Interfaces.All(parent => Covers(reference, parent.InterfaceType));
    }

    /// <summary>The function of a struct above, with the same name and parameters, that has a method in its class.</summary>
    private TqFunction? FindOverridden(TqFunction function, TqStruct structure)
    {
        var method = (MethodDefinition)_backend.Definitions[function];

        for (var above = BaseOf(structure); above != null; above = BaseOf(above))
        {
            var container = _containers.First(candidate => ReferenceEquals(candidate.Struct, above));
            foreach (var candidate in InstanceFunctions(container))
            {
                if (candidate.Name != function.Name || !_backend.RefMethods.ContainsKey(candidate)) continue;

                var other = (MethodDefinition)_backend.Definitions[candidate];
                if (other.Parameters.Select(parameter => parameter.ParameterType.FullName)
                    .SequenceEqual(method.Parameters.Select(parameter => parameter.ParameterType.FullName)))
                    return candidate;
            }
        }

        return null;
    }

    private sealed class ReferenceComparer<T> : IEqualityComparer<T> where T : class
    {
        public static readonly ReferenceComparer<T> Instance = new();

        public bool Equals(T? x, T? y) => ReferenceEquals(x, y);
        public int GetHashCode(T obj) => RuntimeHelpers.GetHashCode(obj);
    }
}
