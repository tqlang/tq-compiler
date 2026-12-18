using Tqc.Dotnet.ProgramMembers;
using Tqc.Dotnet.ModuleBuilder;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Tqc.Dotnet.Runtime;

/// <summary>
/// The preprocessor of `Tq.Runtime.dll`. The runtime is written in C# with attributes of the compiler (`Tq*`): the assembly that
/// comes out of Roslyn is a draft of what Tq sees and what the program needs. This reads that draft, resolves the attributes and
/// substitutes what they stand for, and gives the final assembly, with none of them, and a <see cref="RuntimeManifest"/>:
///
/// - `TqErase`: the type is only there for the C# to read naturally. It is removed, together with the types derived from it (so
///   the attributes go too) and the ones nested in it. If something that stays still uses it, that is an error, unless the
///   attribute says what takes its place.
/// - `TqLowering`: what replaces the use of an erased type (`Ref&lt;T&gt;` is `T`, or `T&amp;` for a value).
/// - `TqNamespace`, `TqStruct`, `TqTypedef`, `TqProtocol`, `TqFunction`, `TqField`: the name that Tq gives them, when there is one;
///   and what makes a member visible to Tq (the others are <see cref="RuntimeManifest.Hidden"/>).
/// - `TqRole`, `TqLinkage`: written to the manifest.
/// - `TqInline`: the method is inlined by the JIT.
///
/// What the names of the attributes are is the language of the compiler. What they are applied to is not: no type or member of the
/// runtime is known by its name.
/// </summary>
public static class RuntimeProcessor
{
    /// <summary>The processed assembly and what it says about itself.</summary>
    public static (byte[] Assembly, RuntimeManifest Manifest) Process(string path)
    {
        var resolver = new DefaultAssemblyResolver();
        DotnetSemanticAnalyser.ConfigureResolver(resolver);
        resolver.AddSearchDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);

        using var assembly = AssemblyDefinition.ReadAssembly(path,
            new ReaderParameters { AssemblyResolver = resolver, InMemory = true, ReadSymbols = false });

        var manifest = new Processor(assembly).Run();

        using var stream = new MemoryStream();
        assembly.Write(stream);
        return (stream.ToArray(), manifest);
    }

    // The language of the compiler: the attributes it reads.
    private const string Erase = "Tq.TqEraseAttribute";
    private const string Role = "Tq.TqRoleAttribute";
    private const string Lowering = "Tq.TqLoweringAttribute";
    private const string Linkage = "Tq.TqLinkageAttribute";
    private const string ReturnValue = "Tq.TqReturnValueAttribute";
    private const string Inline = "Tq.TqInlineAttribute";
    private const string SliceOverload = "Tq.TqSliceOverloadAttribute";
    private const string Getter = "Tq.TqGetterAttribute";
    private const string Indexer = "Tq.TqIndexerAttribute";
    private const string ReturnsSelf = "Tq.TqReturnsSelfAttribute";
    private const string Namespace = "Tq.TqNamespaceAttribute";
    private const string Struct = "Tq.TqStructAttribute";
    private const string Typedef = "Tq.TqTypedefAttribute";
    private const string Protocol = "Tq.TqProtocolAttribute";
    private const string Field = "Tq.TqFieldAttribute";
    private const string Function = "Tq.TqFunctionAttribute";
    private const string Override = "Tq.TqOverrideAttribute";
    private const string Virtual = "Tq.TqVirtualAttribute";
    private const string Abstract = "Tq.TqAbstractAttribute";

    private static readonly string[] TypeKinds = [Namespace, Struct, Typedef, Protocol];
    private static readonly string[] MemberKinds = [Function, Field, Override, Virtual, Abstract];

    private sealed class Processor(AssemblyDefinition assembly)
    {
        private readonly ModuleDefinition _module = assembly.MainModule;

        /// <summary>The erased types, and what takes the place of the ones that have a replacement.</summary>
        private readonly Dictionary<TypeDefinition, TypeReference?> _erased = new();

        private TypeDefinition? _referenceType;
        private readonly HashSet<MethodDefinition> _dereference = [];
        private readonly HashSet<MethodDefinition> _reference = [];

        private readonly List<(string Role, IMemberDefinition Member)> _roles = [];
        private readonly List<IMemberDefinition> _weak = [];
        private readonly List<(IMemberDefinition Member, MethodRole Role)> _operators = [];
        private readonly List<MethodDefinition> _outResults = [];

        /// <summary>The members that say, with `[TqType]`, which integer they have: their key (computed when the names are final) and the kind.</summary>
        private readonly List<(Func<string> Key, int Kind)> _sized = [];
        private readonly List<string> _erasedNames = [];

        public RuntimeManifest Run()
        {
            CollectErased();
            CollectLowerings();
            CollectRolesAndLinkage();

            ResolveInheritance();
            CollectReturnsSelf();
            CheckStatefulStructs();

            var visible = FindVisible();
            ResolveNames();
            LowerEverything();
            InlineMarked();
            AddReferences();
            RemoveErased();

            return Describe(visible);
        }

        // ───────────── what is read ─────────────

        private static CustomAttribute? Find(ICustomAttributeProvider provider, string attribute) =>
            provider.HasCustomAttributes ? provider.CustomAttributes.FirstOrDefault(a => a.AttributeType.FullName == attribute) : null;

        private static bool Has(ICustomAttributeProvider provider, string attribute) => Find(provider, attribute) != null;

        /// <summary>The name of the constant of an enum that an argument of an attribute has.</summary>
        private static string EnumName(CustomAttributeArgument argument)
        {
            var type = argument.Type.Resolve();
            return type?.Fields.FirstOrDefault(field => field.IsStatic && Equals(field.Constant, argument.Value))?.Name
                   ?? throw new RuntimeProcessingException($"The value '{argument.Value}' is not a case of '{argument.Type.FullName}'");
        }

        private static string? NameOf(ICustomAttributeProvider provider, string[] kinds)
        {
            foreach (var kind in kinds)
            {
                if (Find(provider, kind) is { ConstructorArguments: [{ Value: string name }, ..] }) return name;
            }
            return null;
        }

        private void CollectErased()
        {
            // The attribute that erases, and what derives from an erased type or is nested in one.
            var types = _module.GetTypes().ToList();
            foreach (var type in types.Where(type => Has(type, Erase)))
            {
                TypeReference? replacement = Find(type, Erase)!.ConstructorArguments is [{ Value: TypeReference found }] ? found : null;
                _erased[type] = replacement;
            }

            bool grew;
            do
            {
                grew = false;
                foreach (var type in types.Where(type => !_erased.ContainsKey(type)))
                {
                    var derived = type.BaseType is TypeDefinition @base && _erased.ContainsKey(@base);
                    var nested = type.DeclaringType != null && _erased.ContainsKey(type.DeclaringType);
                    if (!derived && !nested) continue;

                    _erased[type] = null;
                    grew = true;
                }
            } while (grew);

            _erasedNames.AddRange(_erased.Keys.Select(type => type.FullName).Order());
        }

        private void CollectLowerings()
        {
            foreach (var type in _erased.Keys)
            {
                if (Find(type, Lowering) is { } own && EnumName(own.ConstructorArguments[0]) == "ReferenceType")
                {
                    if (_referenceType != null)
                        throw new RuntimeProcessingException($"'{_referenceType.FullName}' and '{type.FullName}' both lower the reference type");
                    _referenceType = type;
                }

                foreach (var method in type.Methods)
                    Collect(method, Find(method, Lowering));

                foreach (var property in type.Properties.Where(property => property.GetMethod != null))
                    Collect(property.GetMethod, Find(property, Lowering));
            }

            return;

            void Collect(MethodDefinition method, CustomAttribute? attribute)
            {
                if (attribute == null) return;
                switch (EnumName(attribute.ConstructorArguments[0]))
                {
                    case "Dereference": _dereference.Add(method); break;
                    case "Reference": _reference.Add(method); break;
                    case "ReferenceType": break;
                    default: throw new RuntimeProcessingException($"'{method.FullName}' has a lowering that is not known");
                }
            }
        }

        private void CollectRolesAndLinkage()
        {
            foreach (var type in _module.GetTypes().Where(type => !_erased.ContainsKey(type)))
            {
                foreach (var member in Members(type))
                {
                    if (Find((ICustomAttributeProvider)member, Role) is { } role)
                        _roles.Add((EnumName(role.ConstructorArguments[0]), member));

                    if (Find((ICustomAttributeProvider)member, SliceOverload) != null) _operators.Add((member, MethodRole.Slice));
                    if (Find((ICustomAttributeProvider)member, Getter) != null) _operators.Add((member, MethodRole.Getter));
                    if (Find((ICustomAttributeProvider)member, Indexer) != null) _operators.Add((member, MethodRole.Indexer));

                    // The default of the attribute is strong, which the manifest does not list.
                    if (Find((ICustomAttributeProvider)member, Linkage) is { } linkage
                        && (linkage.ConstructorArguments.Count == 0 || EnumName(linkage.ConstructorArguments[0]) == "weak")
                        && linkage.ConstructorArguments is [{ } given] && EnumName(given) == "weak")
                        _weak.Add(member);
                }
            }

            foreach (var method in _module.GetTypes().Where(type => !_erased.ContainsKey(type)).SelectMany(type => type.Methods))
            {
                var marked = method.Parameters.Where(parameter => Find(parameter, ReturnValue) != null).ToList();
                if (marked.Count == 0) continue;

                if (marked.Count > 1 || marked[0] != method.Parameters[^1] || !marked[0].IsOut || !marked[0].ParameterType.IsByReference
                    || method.ReturnType.FullName != "System.Boolean")
                    throw new RuntimeProcessingException(
                        $"'{method.FullName}': [TqReturnValue] goes on the last parameter, which is an 'out', of a method that returns 'bool'");

                _outResults.Add(method);
            }

            CollectSized();

            var repeated = _roles.GroupBy(role => role.Role).FirstOrDefault(group => group.Count() > 1);
            if (repeated != null)
                throw new RuntimeProcessingException(
                    $"The role '{repeated.Key}' is given to more than one member: {string.Join(", ", repeated.Select(role => role.Member.FullName))}");
        }

        /// <summary>The type, and what it has that an attribute can be on.</summary>
        /// <summary>
        /// `[TqReturnsSelf]`: a method of a protocol that returns the protocol itself, and what implements it (the same name and parameters), are
        /// the methods that give back the reference they were called on.
        /// </summary>
        /// <summary>
        /// A struct that implements a protocol is copied each time it becomes a `*Protocol` (it is boxed), and what its methods change in
        /// the copy is lost: a position that advances, a buffer that grows. So one that has state it changes has to be a class, which is
        /// always behind a reference. A struct whose fields are all `readonly` is safe: its copies are the same.
        /// </summary>
        private void CheckStatefulStructs()
        {
            foreach (var type in _module.GetTypes().Where(type => !_erased.ContainsKey(type)))
            {
                if (!type.IsValueType || type.IsInterface || type.IsEnum || Find(type, Struct) == null) continue;
                if (type.CustomAttributes.Any(attribute => attribute.AttributeType.Name == "IsByRefLikeAttribute")) continue;

                var protocol = type.Interfaces.Select(implementation => implementation.InterfaceType.Resolve()).FirstOrDefault(found => found != null && Has(found, Protocol));
                if (protocol == null) continue;

                var changing = type.Fields.FirstOrDefault(field => !field.IsStatic && !field.IsInitOnly);
                if (changing == null) continue;

                throw new RuntimeProcessingException(
                    $"'{type.FullName}' is a struct that implements the protocol '{protocol.FullName}' and has a field that its methods change ('{changing.Name}'). "
                    + "It is copied when it becomes a `*" + protocol.Name + "`, and what a method changes in the copy is lost: make it a class, or its fields `readonly`");
            }
        }

        private void CollectReturnsSelf()
        {
            foreach (var type in _module.GetTypes().Where(type => !_erased.ContainsKey(type)).ToList())
            {
                if (type.IsInterface)
                {
                    foreach (var method in type.Methods.Where(method => Find(method, ReturnsSelf) != null))
                    {
                        // if (method.IsStatic || method.ReturnType.FullName != type.FullName)
                        //     throw new RuntimeProcessingException(
                        //         $"'{method.FullName}' is '[TqReturnsSelf]', but it is not a method that returns '{type.FullName}', the protocol it is in");
                        _operators.Add((method, MethodRole.ReturnsSelf));
                    }
                    continue;
                }

                var marked = new List<MethodDefinition>();
                var seen = new HashSet<TypeDefinition>();
                Collect(type);
                if (marked.Count == 0) continue;

                foreach (var method in type.Methods.Where(method => !method.IsStatic && !method.IsConstructor))
                {
                    if (marked.Any(candidate => candidate.Name == method.Name && ParametersOf(candidate) == ParametersOf(method)))
                        _operators.Add((method, MethodRole.ReturnsSelf));
                }

                void Collect(TypeDefinition current)
                {
                    foreach (var implementation in current.Interfaces)
                    {
                        if (implementation.InterfaceType is not TypeDefinition definition || !seen.Add(definition)) continue;
                        marked.AddRange(definition.Methods.Where(method => Find(method, ReturnsSelf) != null));
                        Collect(definition);
                    }
                }
            }
        }

        private static IEnumerable<IMemberDefinition> Members(TypeDefinition type)
        {
            yield return type;
            foreach (var method in type.Methods) yield return method;
            foreach (var field in type.Fields) yield return field;
            foreach (var property in type.Properties) yield return property;
        }

        // ───────────── inheritance ─────────────

        /// <summary>
        /// A struct of Tq can extend another one and implement protocols; a struct of C# cannot, and Tq sees the runtime as .NET. So what
        /// the attributes say becomes what .NET has: an `@abstract` struct is an interface (its `@virtual` functions are the methods of it),
        /// and a struct that extends or implements is a struct that implements those interfaces (its `@override` functions are the ones that
        /// implement them). The runtime depends on nothing outside itself: everything a struct extends or implements is in it.
        /// </summary>
        private void ResolveInheritance()
        {
            var types = _module.GetTypes().Where(type => !_erased.ContainsKey(type)).ToList();

            // First the abstract structs become interfaces; then what extends or implements them gets the interfaces.
            foreach (var type in types.Where(type => type.IsValueType && Has(type, Abstract))) MakeInterface(type);

            foreach (var type in types)
            {
                if (Find(type, Struct) is not { } attribute) continue;

                foreach (var related in RelatedTypes(attribute))
                {
                    if (related is not TypeDefinition definition || definition.Module != _module)
                        throw new RuntimeProcessingException(
                            $"'{type.FullName}' extends or implements '{related.FullName}', which is not in the runtime: it depends on nothing outside itself");
                    if (!definition.IsInterface)
                        throw new RuntimeProcessingException(
                            $"'{type.FullName}' extends or implements '{definition.FullName}', which is not an '[TqAbstract]' struct or a protocol");

                    if (type.Interfaces.All(existing => existing.InterfaceType.FullName != definition.FullName))
                        type.Interfaces.Add(new InterfaceImplementation(definition));
                }

                if (type.IsInterface) continue;
                ImplementInterfaces(type);
            }
        }

        private static IEnumerable<TypeReference> RelatedTypes(CustomAttribute attribute)
        {
            foreach (var argument in attribute.ConstructorArguments)
            {
                if (argument.Value is TypeReference one) yield return one;
                else if (argument.Value is CustomAttributeArgument[] many)
                    foreach (var element in many)
                        if (element.Value is TypeReference each) yield return each;
            }
        }

        private void MakeInterface(TypeDefinition type)
        {
            if (type.Fields.Any(field => !field.IsStatic))
                throw new RuntimeProcessingException($"'{type.FullName}' is '[TqAbstract]' and cannot have fields: it is an interface in .NET");

            type.Attributes = (type.Attributes & ~(TypeAttributes.Sealed | TypeAttributes.SequentialLayout | TypeAttributes.BeforeFieldInit))
                              | TypeAttributes.Interface | TypeAttributes.Abstract;
            type.BaseType = null;
            type.ClassSize = -1;
            type.PackingSize = -1;

            foreach (var method in type.Methods.Where(method => !method.IsConstructor && !method.IsStatic).ToList())
            {
                if (!Has(method, Virtual) && !Has(method, Abstract))
                    throw new RuntimeProcessingException(
                        $"'{method.FullName}' is in an '[TqAbstract]' struct and is not '[TqVirtual]' or '[TqAbstract]': it would have no place in an interface");

                method.Attributes = MethodAttributes.Public | MethodAttributes.Abstract | MethodAttributes.Virtual | MethodAttributes.NewSlot
                                    | MethodAttributes.HideBySig | (method.Attributes & MethodAttributes.SpecialName);
                method.ImplAttributes = MethodImplAttributes.IL;
                method.Body = null;
                method.AggressiveInlining = false;
            }

            foreach (var constructor in type.Methods.Where(method => method.IsConstructor).ToList()) type.Methods.Remove(constructor);
        }

        /// <summary>The functions of the struct that are `@override` implement the methods of the interfaces by name and signature.</summary>
        private void ImplementInterfaces(TypeDefinition type)
        {
            var required = new List<MethodDefinition>();
            var seen = new HashSet<TypeDefinition>();
            Collect(type);

            foreach (var method in type.Methods.Where(method => Has(method, Override)))
            {
                var implemented = required.FirstOrDefault(candidate => candidate.Name == method.Name && ParametersOf(candidate) == ParametersOf(method));
                if (implemented == null)
                    throw new RuntimeProcessingException($"'{method.FullName}' is '[TqOverride]', but '{type.FullName}' extends and implements nothing that has it");

                method.Attributes |= MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.NewSlot | MethodAttributes.Public;
            }

            foreach (var method in required.Where(method => !type.Methods.Any(candidate =>
                         candidate.Name == method.Name && ParametersOf(candidate) == ParametersOf(method) && candidate.IsVirtual)))
                throw new RuntimeProcessingException($"'{type.FullName}' does not implement '{method.FullName}'");

            return;

            void Collect(TypeDefinition current)
            {
                foreach (var implementation in current.Interfaces)
                {
                    if (implementation.InterfaceType is not TypeDefinition definition || !seen.Add(definition)) continue;
                    required.AddRange(definition.Methods.Where(method => method.IsAbstract));
                    Collect(definition);
                }
            }
        }

        // ───────────── references ─────────────

        /// <summary>
        /// `*S` of a struct by value is a reference that can be kept (a field, an element of a list), so every struct of the runtime has what
        /// the ones of Tq have: the class `Ref` (what `*S` is, with the property `Value`, a `ref S`), and `Box`, the sealed class that
        /// holds the struct. They are nested in the struct, as `ModuleEmitter` makes them for the structs of Tq, and the backend finds them by name.
        /// </summary>
        private void AddReferences()
        {
            foreach (var type in _module.GetTypes().Where(type => !_erased.ContainsKey(type)).ToList())
            {
                if (!type.IsValueType || type.IsInterface || type.IsEnum || Find(type, Struct) == null) continue;

                // A `ref struct` cannot be a field of a class.
                if (type.CustomAttributes.Any(attribute => attribute.AttributeType.Name == "IsByRefLikeAttribute")) continue;

                AddReference(type);
            }
        }

        private void AddReference(TypeDefinition type)
        {
            var objectType = _module.TypeSystem.Object;
            var voidType = _module.TypeSystem.Void;
            const MethodAttributes constructorAttributes = MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName;

            TypeReference Self(TypeDefinition definition)
            {
                if (!definition.HasGenericParameters) return definition;
                var self = new GenericInstanceType(definition);
                foreach (var parameter in definition.GenericParameters) self.GenericArguments.Add(parameter);
                return self;
            }

            MethodReference On(MethodReference method, TypeReference host)
            {
                if (host is not GenericInstanceType generic) return method;
                var rebased = new MethodReference(method.Name, method.ReturnType, generic) { HasThis = method.HasThis };
                foreach (var parameter in method.Parameters) rebased.Parameters.Add(new ParameterDefinition(parameter.ParameterType));
                return rebased;
            }

            var reference = new TypeDefinition("", "Ref", TypeAttributes.NestedPublic | TypeAttributes.Class | TypeAttributes.Abstract | TypeAttributes.BeforeFieldInit, objectType);
            var box = new TypeDefinition("", "Box", TypeAttributes.NestedPublic | TypeAttributes.Class | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit, null);
            foreach (var parameter in type.GenericParameters)
            {
                reference.GenericParameters.Add(new GenericParameter(parameter.Name, reference));
                box.GenericParameters.Add(new GenericParameter(parameter.Name, box));
            }

            var referenceSelf = Self(reference);
            var boxSelf = Self(box);
            box.BaseType = referenceSelf;
            var value = Self(type);
            var byReference = new ByReferenceType(value);

            // `Ref`: what `*S` is.
            var referenceConstructor = new MethodDefinition(".ctor", constructorAttributes, voidType);
            var il = referenceConstructor.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, new MethodReference(".ctor", voidType, objectType) { HasThis = true });
            il.Emit(OpCodes.Ret);
            reference.Methods.Add(referenceConstructor);

            var getter = new MethodDefinition("get_Value",
                MethodAttributes.Public | MethodAttributes.Abstract | MethodAttributes.Virtual | MethodAttributes.NewSlot | MethodAttributes.HideBySig | MethodAttributes.SpecialName,
                byReference);
            reference.Methods.Add(getter);
            reference.Properties.Add(new PropertyDefinition("Value", PropertyAttributes.None, byReference) { GetMethod = getter });

            // `Box`: the struct, and the access to it.
            var field = new FieldDefinition("__value", FieldAttributes.Public, value);
            box.Fields.Add(field);
            FieldReference fieldOn = boxSelf is GenericInstanceType boxGeneric ? new FieldReference(field.Name, field.FieldType, boxGeneric) : field;

            var withValue = new MethodDefinition(".ctor", constructorAttributes, voidType);
            withValue.Parameters.Add(new ParameterDefinition("value", ParameterAttributes.None, value));
            il = withValue.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, On(referenceConstructor, referenceSelf));
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Stfld, fieldOn);
            il.Emit(OpCodes.Ret);
            box.Methods.Add(withValue);

            // `__pointer`: where the struct is, if the `Box` does not have it (it is a variable of the stack); see ModuleEmitter.Hierarchy.
            var pointerField = new FieldDefinition("__pointer", FieldAttributes.Public, _module.TypeSystem.IntPtr);
            box.Fields.Add(pointerField);
            FieldReference pointerOn = boxSelf is GenericInstanceType pointerGeneric ? new FieldReference(pointerField.Name, pointerField.FieldType, pointerGeneric) : pointerField;

            var pointing = new MethodDefinition(".ctor", constructorAttributes, voidType);
            pointing.Parameters.Add(new ParameterDefinition("address", ParameterAttributes.None, _module.TypeSystem.IntPtr));
            il = pointing.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, On(referenceConstructor, referenceSelf));
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Stfld, pointerOn);
            il.Emit(OpCodes.Ret);
            box.Methods.Add(pointing);

            var empty = new MethodDefinition(".ctor", constructorAttributes, voidType);
            il = empty.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, On(referenceConstructor, referenceSelf));
            il.Emit(OpCodes.Ret);
            box.Methods.Add(empty);

            var access = new MethodDefinition("get_Value",
                MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.HideBySig | MethodAttributes.SpecialName,
                byReference);
            il = access.Body.GetILProcessor();
            var owns = il.Create(OpCodes.Nop);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, pointerOn);
            il.Emit(OpCodes.Brfalse, owns);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, pointerOn);
            il.Emit(OpCodes.Ret);
            il.Append(owns);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldflda, fieldOn);
            il.Emit(OpCodes.Ret);
            box.Methods.Add(access);
            box.Properties.Add(new PropertyDefinition("Value", PropertyAttributes.None, byReference) { GetMethod = access });

            type.NestedTypes.Add(reference);
            type.NestedTypes.Add(box);
        }

        // ───────────── what Tq sees ─────────────

        /// <summary>
        /// A type is seen by Tq if it says what it is in Tq (a namespace, a struct, a typedef, a protocol), and what it has, only if
        /// it says so too: the functions and fields of a namespace or a struct. A protocol and a typedef are seen whole.
        /// </summary>
        private HashSet<IMemberDefinition> FindVisible()
        {
            HashSet<IMemberDefinition> visible = [];

            foreach (var type in _module.GetTypes().Where(type => !_erased.ContainsKey(type)))
            {
                if (!TypeKinds.Any(kind => Has(type, kind))) continue;

                visible.Add(type);
                var whole = Has(type, Protocol) || Has(type, Typedef);

                foreach (var member in Members(type).Skip(1))
                {
                    if (whole || MemberKinds.Any(kind => Has((ICustomAttributeProvider)member, kind))) visible.Add(member);
                }

                // A property is seen with its accessors.
                foreach (var property in type.Properties.Where(visible.Contains))
                {
                    if (property.GetMethod != null) visible.Add(property.GetMethod);
                    if (property.SetMethod != null) visible.Add(property.SetMethod);
                }

                // The constructors of a struct make the values of it.
                if (Has(type, Struct))
                {
                    foreach (var constructor in type.Methods.Where(method => method.IsConstructor && !method.IsStatic && method.IsPublic))
                        visible.Add(constructor);
                }
            }

            return visible;
        }

        // ───────────── names ─────────────

        /// <summary>
        /// Gives the names that the attributes ask for. An interface function that is renamed takes with it the functions of the
        /// types that implement it, which are found by the name and the parameters they had: .NET matches them by that.
        /// </summary>
        private void ResolveNames()
        {
            var renamedInterfaceMethods = new List<(MethodDefinition Method, string OldName, string Signature, string NewName)>();

            foreach (var type in _module.GetTypes().Where(type => !_erased.ContainsKey(type)))
            {
                if (NameOf(type, TypeKinds) is { } typeName) type.Name = typeName;
                else if (type.DeclaringType == null && type.Namespace.Length > 0 && Has(type, Namespace))
                {
                    // `[TqNamespace]` without a name: the functions and fields are the ones of the .NET namespace the class is in. It is
                    // given the name of that namespace, which is how the builder of the module knows it is the namespace itself.
                    type.Name = type.Namespace[(type.Namespace.LastIndexOf('.') + 1)..];
                }

                foreach (var method in type.Methods.ToList())
                {
                    if (NameOf(method, [Function]) is not { } name || name == method.Name) continue;

                    if (type.IsInterface) renamedInterfaceMethods.Add((method, method.Name, ParametersOf(method), name));
                    method.Name = name;
                }

                foreach (var field in type.Fields)
                {
                    if (NameOf(field, [Field]) is { } name) field.Name = name;
                }

                foreach (var property in type.Properties)
                {
                    if (NameOf(property, [Field, Function]) is not { } name || name == property.Name) continue;

                    var old = property.Name;
                    property.Name = name;
                    if (property.GetMethod is { } getter && getter.Name == $"get_{old}") getter.Name = $"get_{name}";
                    if (property.SetMethod is { } setter && setter.Name == $"set_{old}") setter.Name = $"set_{name}";
                }
            }

            foreach (var (method, oldName, signature, newName) in renamedInterfaceMethods)
            {
                foreach (var implementor in _module.GetTypes().Where(type => type.Interfaces.Any(i =>
                             i.InterfaceType is TypeDefinition d && ReferenceEquals(d, method.DeclaringType)
                             || i.InterfaceType is GenericInstanceType { ElementType: TypeDefinition g } && ReferenceEquals(g, method.DeclaringType))))
                {
                    foreach (var candidate in implementor.Methods.Where(candidate =>
                                 candidate.Name == oldName && ParametersOf(candidate) == signature && !candidate.HasOverrides))
                        candidate.Name = newName;
                }
            }
        }

        private static string ParametersOf(MethodDefinition method) =>
            string.Join(",", method.Parameters.Select(parameter => parameter.ParameterType.FullName));

        // ───────────── lowering ─────────────

        private void LowerEverything()
        {
            foreach (var type in _module.GetTypes().Where(type => !_erased.ContainsKey(type)))
            {
                if (type.BaseType != null) type.BaseType = Rewrite(type.BaseType, type.FullName);
                foreach (var implemented in type.Interfaces) implemented.InterfaceType = Rewrite(implemented.InterfaceType, type.FullName);

                foreach (var field in type.Fields) field.FieldType = Rewrite(field.FieldType, field.FullName);
                foreach (var property in type.Properties) property.PropertyType = Rewrite(property.PropertyType, property.FullName);
                foreach (var @event in type.Events) @event.EventType = Rewrite(@event.EventType, @event.FullName);

                foreach (var method in type.Methods) LowerMethod(method);
            }
        }

        private void LowerMethod(MethodDefinition method)
        {
            var where = method.FullName;
            method.ReturnType = Rewrite(method.ReturnType, where);
            foreach (var parameter in method.Parameters) parameter.ParameterType = Rewrite(parameter.ParameterType, where);
            foreach (var generic in method.GenericParameters)
                foreach (var constraint in generic.Constraints)
                    constraint.ConstraintType = Rewrite(constraint.ConstraintType, where);

            if (!method.HasBody) return;

            var body = method.Body;
            foreach (var variable in body.Variables) variable.VariableType = Rewrite(variable.VariableType, where);

            var instructions = body.Instructions;
            for (var i = 0; i < instructions.Count; i++)
            {
                var instruction = instructions[i];
                switch (instruction.Operand)
                {
                    case MethodReference reference:
                        LowerCall(instruction, reference, i + 1 < instructions.Count ? instructions[i + 1] : null, where);
                        break;

                    case FieldReference field when field is not FieldDefinition:
                        field.DeclaringType = Rewrite(field.DeclaringType, where);
                        field.FieldType = Rewrite(field.FieldType, where);
                        break;

                    case TypeReference type:
                        instruction.Operand = Rewrite(type, where);
                        break;
                }
            }
        }

        private void LowerCall(Instruction instruction, MethodReference reference, Instruction? next, string where)
        {
            var element = reference is GenericInstanceMethod generic ? generic.ElementMethod : reference;
            var definition = element as MethodDefinition ?? SafeResolve(element);

            if (definition != null && _reference.Contains(definition))
            {
                // `AsRef`: what it is given is already the reference.
                var argument = Rewrite(((GenericInstanceMethod)reference).GenericArguments[0], where);
                if (!IsReferenceType(argument, where))
                    throw new RuntimeProcessingException($"'{where}' makes a reference of a value of '{argument.FullName}', which is a value: only a class or an interface can be");

                Remove(instruction);
                return;
            }

            if (definition != null && _dereference.Contains(definition))
            {
                // `Derref`: what the reference refers to. A reference to a class is the class, so what reads it from the reference goes too.
                var argument = Rewrite(((GenericInstanceType)reference.DeclaringType).GenericArguments[0], where);
                Remove(instruction);

                if (IsReferenceType(argument, where))
                {
                    if (next is { OpCode.Code: Code.Ldind_Ref or Code.Ldobj }) Remove(next);
                    else if (next is { OpCode.Code: Code.Stind_Ref or Code.Stobj })
                        throw new RuntimeProcessingException($"'{where}' writes to a reference to a class: only reading it is lowered");
                }
                return;
            }

            // The constructor of an erased type that has a replacement is the one of the replacement.
            if (element.Name == ".ctor" && element.DeclaringType is TypeDefinition erasedType
                && _erased.TryGetValue(erasedType, out var replacement) && replacement != null)
            {
                var constructor = new MethodReference(".ctor", _module.TypeSystem.Void, replacement) { HasThis = true };
                foreach (var parameter in element.Parameters)
                    constructor.Parameters.Add(new ParameterDefinition(Rewrite(parameter.ParameterType, where)));
                instruction.Operand = _module.ImportReference(constructor);
                return;
            }

            if (reference is GenericInstanceMethod instance)
            {
                for (var i = 0; i < instance.GenericArguments.Count; i++)
                    instance.GenericArguments[i] = Rewrite(instance.GenericArguments[i], where);
            }

            if (element is MethodDefinition) return;

            // A reference made of what was in the metadata of the draft: its signature has the types the draft had.
            element.DeclaringType = Rewrite(element.DeclaringType, where);
            element.ReturnType = Rewrite(element.ReturnType, where);
            foreach (var parameter in element.Parameters) parameter.ParameterType = Rewrite(parameter.ParameterType, where);
        }

        private static void Remove(Instruction instruction)
        {
            instruction.OpCode = OpCodes.Nop;
            instruction.Operand = null;
        }

        private static MethodDefinition? SafeResolve(MethodReference reference)
        {
            try { return reference.Resolve(); }
            catch (AssemblyResolutionException) { return null; }
        }

        private bool IsReferenceType(TypeReference type, string where)
        {
            switch (type)
            {
                case GenericParameter:
                    throw new RuntimeProcessingException($"'{where}' lowers a reference to a type that is still a generic parameter ('{type.Name}')");
                case ByReferenceType or PointerType:
                    throw new RuntimeProcessingException($"'{where}' lowers a reference to '{type.FullName}'");
                case ArrayType:
                    return true;
            }

            try { return type.Resolve() is { IsValueType: false }; }
            catch (AssemblyResolutionException) { return !type.IsValueType; }
        }

        /// <summary>What a use of a type becomes: the same type, unless it is erased, or has one erased in it.</summary>
        private TypeReference Rewrite(TypeReference type, string where)
        {
            switch (type)
            {
                case GenericInstanceType instance:
                {
                    if (instance.ElementType is TypeDefinition definition && ReferenceEquals(definition, _referenceType))
                    {
                        var argument = Rewrite(instance.GenericArguments[0], where);
                        return IsReferenceType(argument, where) ? argument : new ByReferenceType(argument);
                    }

                    Rewrite(instance.ElementType, where);
                    for (var i = 0; i < instance.GenericArguments.Count; i++)
                        instance.GenericArguments[i] = Rewrite(instance.GenericArguments[i], where);
                    return instance;
                }

                case ByReferenceType reference:
                {
                    var element = Rewrite(reference.ElementType, where);
                    return element is ByReferenceType ? element : ReferenceEquals(element, reference.ElementType) ? reference : new ByReferenceType(element);
                }

                case ArrayType array:
                {
                    var element = Rewrite(array.ElementType, where);
                    return ReferenceEquals(element, array.ElementType) ? array : new ArrayType(element, array.Rank);
                }

                case PointerType pointer:
                {
                    var element = Rewrite(pointer.ElementType, where);
                    return ReferenceEquals(element, pointer.ElementType) ? pointer : new PointerType(element);
                }

                case TypeDefinition definition when _erased.TryGetValue(definition, out var replacement):
                    return replacement != null
                        ? _module.ImportReference(replacement)
                        : throw new RuntimeProcessingException(
                            $"'{where}' uses '{definition.FullName}', which is erased: it exists only for the C# source, and what uses it has to be lowered");

                default:
                    return type;
            }
        }

        // ───────────── inline and removal ─────────────

        private void InlineMarked()
        {
            foreach (var method in _module.GetTypes().Where(type => !_erased.ContainsKey(type)).SelectMany(type => type.Methods))
            {
                if (Has(method, Inline)) method.ImplAttributes |= MethodImplAttributes.AggressiveInlining;
            }
        }

        private void CollectSized()
        {
            const string attribute = "Tq.TqTypeAttribute";

            static int? KindOf(ICustomAttributeProvider provider) =>
                Find(provider, attribute) is { ConstructorArguments: [{ Value: int kind }] } ? kind : null;

            foreach (var type in _module.GetTypes().Where(type => !_erased.ContainsKey(type)))
            {
                foreach (var field in type.Fields)
                    if (KindOf(field) is { } kind) _sized.Add((() => field.FullName, kind));

                foreach (var property in type.Properties)
                    if (KindOf(property) is { } kind) _sized.Add((() => property.FullName, kind));

                foreach (var method in type.Methods)
                {
                    if (KindOf(method.MethodReturnType) is { } result) _sized.Add((() => method.FullName + "#return", result));

                    for (var index = 0; index < method.Parameters.Count; index++)
                    {
                        var position = index;
                        if (KindOf(method.Parameters[index]) is { } kind) _sized.Add((() => method.FullName + "#" + position, kind));
                    }
                }
            }
        }

        private void RemoveErased()
        {
            foreach (var type in _erased.Keys.ToList())
            {
                if (type.DeclaringType != null) type.DeclaringType.NestedTypes.Remove(type);
                else _module.Types.Remove(type);
            }

            // What an attribute of the language was on is not marked any more.
            var erasedNames = _erased.Keys.Select(type => type.FullName).ToHashSet();
            erasedNames.UnionWith(_erasedNames);

            foreach (var provider in AllProviders())
            {
                if (!provider.HasCustomAttributes) continue;
                for (var i = provider.CustomAttributes.Count - 1; i >= 0; i--)
                {
                    if (IsErasedAttribute(provider.CustomAttributes[i].AttributeType)) provider.CustomAttributes.RemoveAt(i);
                }
            }

            return;

            bool IsErasedAttribute(TypeReference type) => type.Resolve() is { } resolved
                ? _erased.ContainsKey(resolved) || erasedNames.Contains(resolved.FullName)
                : erasedNames.Contains(type.FullName);
        }

        private IEnumerable<ICustomAttributeProvider> AllProviders()
        {
            yield return assembly;
            yield return _module;

            foreach (var type in _module.GetTypes())
            {
                yield return type;
                foreach (var field in type.Fields) yield return field;
                foreach (var property in type.Properties) yield return property;
                foreach (var @event in type.Events) yield return @event;

                foreach (var generic in type.GenericParameters) yield return generic;

                foreach (var method in type.Methods)
                {
                    yield return method;
                    yield return method.MethodReturnType;
                    foreach (var parameter in method.Parameters) yield return parameter;
                    foreach (var generic in method.GenericParameters) yield return generic;
                }
            }
        }

        // ───────────── what is written ─────────────

        private RuntimeManifest Describe(HashSet<IMemberDefinition> visible)
        {
            var manifest = new RuntimeManifest { Erased = _erasedNames };

            foreach (var (role, member) in _roles) manifest.Roles[role] = member.FullName;
            manifest.OutResults.AddRange(_outResults.Select(method => method.FullName).Order());
            foreach (var (key, kind) in _sized) manifest.Sized[key()] = ((SizedInteger)kind).ToString();
            manifest.Weak.AddRange(_weak.Select(member => member.FullName).Order());
            foreach (var (member, role) in _operators) manifest.Operators[member.FullName] = role.ToString();

            foreach (var type in _module.GetTypes())
            {
                foreach (var member in Members(type))
                {
                    if (!visible.Contains(member)) manifest.Hidden.Add(member.FullName);
                }
            }

            manifest.Hidden.Sort(StringComparer.Ordinal);
            return manifest;
        }
    }
}
