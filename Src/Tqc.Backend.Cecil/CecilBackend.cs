using Mono.Cecil;
using Mono.Cecil.Cil;
using Tqc.Diagnostics;
using Tqc.Dotnet.ProgramMembers;
using Tqc.IR.ProgramMembers;
using Tqc.IR.Targets;
using Tqc.IR.ProgramMembers.Tq;

namespace Tqc.Backend.Cecil;

/// <summary>
/// Compiles each Tq module to an assembly of its own, with Mono.Cecil. The modules are emitted in dependency order
/// with one backend, because the assembly of a module refers to the definitions of the ones before it.
///
/// What a module becomes: a namespace with members is a static class (child namespaces and the types in it are nested in
/// it, its functions and fields are its static members); a struct is a class (`@refonly`) or a value type; a `typedef` is
/// an enum.
/// What is emitted is the structure: types, fields, properties and the signatures of the functions. The code of a
/// function is not translated yet: its body throws `NotImplementedException` (automatic properties and default
/// constructors are real).
///
/// Usage: <c>AddDotnetModule</c> for each dotnet module, <c>Emit</c> for each Tq module, then <c>Write</c>.
/// Whatever cannot be emitted is reported to the diagnostics.
/// </summary>
public sealed class CecilBackend(DiagnosticBag diagnostics)
{
    /// <summary>What this backend answers about the sizes of the types that depend on the target: `int` is System.Int32, `iptr` is 32 or 64 bits.</summary>
    public static TargetAbi Abi { get; } = new(8, [32], [32, 64]);

    /// <summary>
    /// Marks each assembly as built for debugging (`[assembly: Debuggable(Default | DisableOptimizations)]`, as the C# compiler does in
    /// Debug): the JIT does not optimize it, and a debugger treats it as code to stop in. The symbols are written either way.
    /// </summary>
    public bool Debuggable { get; init; }

    private readonly List<AssemblyDefinition> _dotnetAssemblies = [];
    private readonly List<(AssemblyDefinition Assembly, string Name, bool IsEntry)> _emitted = [];
    private CoreTypes? _core;
    private TqRuntimeAssembly? _runtime;

    internal DiagnosticBag Diagnostics => diagnostics;
    internal CoreTypes Core => _core ??= new CoreTypes(_dotnetAssemblies);
    /// <summary>Where the processed runtime is kept between builds; without it, it is made on every build.</summary>
    public Tqc.Incremental.CacheDirectory? Cache { get; init; }

    private TqRuntimeAssembly LoadRuntime()
    {
        try
        {
            var runtime = new TqRuntimeAssembly(Tqc.Dotnet.Runtime.ProcessedRuntime.Load(Cache));
            RegisterRuntimeReferences(runtime);
            return runtime;
        }
        catch (Tqc.Dotnet.Runtime.RuntimeProcessingException exception) { throw new BackendError(exception.Message); }
    }

    internal TqRuntimeAssembly Runtime => _runtime ??= LoadRuntime();

    /// <summary>
    /// The structs of the runtime have the `Ref` and `Box` that the ones of Tq have (the processor of the runtime made them), so `*S`
    /// of one is a reference that can be kept.
    /// </summary>
    private void RegisterRuntimeReferences(TqRuntimeAssembly runtime)
    {
        foreach (var type in runtime.Assembly.MainModule.GetTypes())
        {
            if (!type.IsValueType || type.IsInterface) continue;

            var reference = type.NestedTypes.FirstOrDefault(nested => nested.Name == "Ref");
            var box = type.NestedTypes.FirstOrDefault(nested => nested.Name == "Box");
            var getter = reference?.Methods.FirstOrDefault(method => method.Name == "get_Value");
            if (reference == null || box == null || getter == null || !box.Fields.Any(field => field.Name == "__value")) continue;

            RefInterfaces[type.FullName] = reference;
            RefInterfaceNames.Add(reference.FullName);
            RefBoxes[type.FullName] = box;
            RefGetters[type.FullName] = getter;
        }
    }

    /// <summary>What was emitted, by the member of the IR it came from; later modules refer to it.</summary>
    internal Dictionary<object, IMemberDefinition> Definitions { get; } = new(ReferenceEqualityComparer.Instance);

    /// <summary>The constructor a class without constructors gets, and the storage of automatic properties.</summary>
    internal Dictionary<TqStruct, MethodDefinition> DefaultConstructors { get; } = new(ReferenceEqualityComparer.Instance);
    internal Dictionary<TqProperty, FieldDefinition> BackingFields { get; } = new(ReferenceEqualityComparer.Instance);

    // The hierarchy of structs by value (see ModuleEmitter.Hierarchy), found by the full name of the value type.
    /// <summary>The nested interface `Ref` of each struct of a hierarchy, and the names of them all.</summary>
    internal Dictionary<string, TypeDefinition> RefInterfaces { get; } = [];
    internal HashSet<string> RefInterfaceNames { get; } = [];

    /// <summary>The generic `[InlineArray(N)]` struct of each length (`[N]T` as a parameter or as what a function returns), by `N`.</summary>
    internal Dictionary<string, TypeDefinition> InlineArrays { get; } = [];

    /// <summary>The element and the length of each instance of those structs, found by the full name of the type.</summary>
    internal Dictionary<string, (TypeReference Element, int Length)> InlineArrayInfo { get; } = [];

    /// <summary>`S.Box`, the class that has the value of each struct of a hierarchy.</summary>
    internal Dictionary<string, TypeDefinition> RefBoxes { get; } = [];

    /// <summary>`__base`: the field of a struct that holds the one it extends.</summary>
    internal Dictionary<string, FieldDefinition> BaseFields { get; } = [];

    /// <summary>The `Dispose` of each struct that has a destructor (the one it declares, or the one that destroys its fields).</summary>
    internal Dictionary<TqStruct, MethodDefinition> DisposeMethods { get; } = [];

    /// <summary>property `ref S Value` (`get_Value`) of the interface of the struct.</summary>
    internal Dictionary<string, MethodDefinition> RefGetters { get; } = [];

    /// <summary>The method of the interface of a struct for each of its functions.</summary>
    internal Dictionary<TqFunction, MethodDefinition> RefMethods { get; } = new(ReferenceEqualityComparer.Instance);

    /// <summary>The signature of each function that may differ from how it was declared (see ModuleEmitter.Signatures).</summary>
    internal Dictionary<TqFunction, FunctionShape> Shapes { get; } = new(ReferenceEqualityComparer.Instance);

    /// <summary>The methods that give their result through a last parameter `out`, with the type of it.</summary>
    internal Dictionary<MethodDefinition, TypeReference> OutResults { get; } = new(ReferenceEqualityComparer.Instance);

    /// <summary>The assemblies of a dotnet module are searched for the base types before `System.Runtime`, which is implicit.</summary>
    public void AddDotnetModule(IModule module)
    {
        if (module is DotnetModule dotnet) _dotnetAssemblies.AddRange(dotnet.Assemblies);
    }

    /// <summary>Emits a module. `isEntry` makes it a program: its `main` is the entry point.</summary>
    public void Emit(IModule module, string name, bool isEntry)
    {
        if (module is not TqModule tqModule) throw new ArgumentException("module is not TqModule", nameof(module));

        try
        {
            var assembly = new ModuleEmitter(this, tqModule, name, isEntry).Emit();
            _emitted.Add((assembly, name, isEntry));
        }
        catch (BackendError error)
        {
            diagnostics.ReportError(error);
        }
    }

    /// <summary>Writes `Name.dll` of each module (and `Tq.Runtime.dll` if it is used) to the directory.</summary>
    public void Write(string directory)
    {
        Directory.CreateDirectory(directory);

        foreach (var (assembly, name, isEntry) in _emitted)
        {
            VerifyImports(assembly.MainModule);
            
            // The `.pdb` (portable) is next to the `.dll`: where each statement is, the variables and the blocks where they are valid.
            assembly.Write(Path.Combine(directory, name + ".dll"),
                new WriterParameters { WriteSymbols = true, SymbolWriterProvider = new PortablePdbWriterProvider() });
            if (isEntry) File.WriteAllText(Path.Combine(directory, name + ".runtimeconfig.json"), RuntimeConfig());
        }

        _runtime?.Assembly.Write(Path.Combine(directory, TqRuntimeAssembly.Name + ".dll"));
    }
    
    static void VerifyImports(ModuleDefinition module)
    {
        static IEnumerable<TypeReference> Walk(TypeReference t)
        {
            yield return t;
            if (t is TypeSpecification spec) foreach (var x in Walk(spec.ElementType)) yield return x;
            if (t is GenericInstanceType g) foreach (var a in g.GenericArguments) foreach (var x in Walk(a)) yield return x;
        }

        foreach (var type in module.GetTypes())
        foreach (var method in type.Methods.Where(m => m.HasBody))
        {
            foreach (var v in method.Body.Variables)
            foreach (var t in Walk(v.VariableType))
                if (t is not GenericParameter && t.Module != module)
                    Console.Error.WriteLine($"{method.FullName}: local {v.Index} usa {t.FullName} de outro módulo");

            foreach (var i in method.Body.Instructions)
                if (i.Operand is TypeReference tr)
                    foreach (var t in Walk(tr))
                        if (t is not GenericParameter && t.Module != module)
                            Console.Error.WriteLine($"{method.FullName}: IL_{i.Offset:x4} {i.OpCode} usa {t.FullName} de outro módulo");
        }
    }

    /// <summary>
    /// What `dotnet Name.dll` needs to know to start the program: the newest runtime that is installed (10 or newer), the one the
    /// reference assemblies it was compiled against belong to.
    /// </summary>
    private static string RuntimeConfig() => $$"""
        {
          "runtimeOptions": {
            "tfm": "{{Tqc.Dotnet.DotnetInstallation.TargetFramework}}",
            "framework": {
              "name": "Microsoft.NETCore.App",
              "version": "{{Tqc.Dotnet.DotnetInstallation.RuntimeVersion}}"
            }
          }
        }
        """;
}
