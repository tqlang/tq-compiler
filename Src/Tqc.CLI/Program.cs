using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Tqc.Backend.Cecil;
using Tqc.Backend.Rust;
using Tqc.Build.Model;
using Tqc.Build.Toml;
using Tqc.Diagnostics;
using Tqc.Dotnet;
using Tqc.Incremental;
using Tqc.IR.ProgramMembers;
using Tqc.IR.ProgramMembers.Primitive;
using Tqc.IR.Targets;
using Tqc.Semantics;
using Tqc.Syntax;

namespace Tqc.CLI;

static class Program
{
    static void Main(string[] args)
    {
        if (args.Length == 0)
        {
            Console.WriteLine("Usage: tqc build_toml [build file (default: ./build.toml)] [--dump-ir] [--debug]");
            Console.WriteLine("       tqc lsp [--build-file=path]");
            Environment.Exit(1);
        }
        
        switch (args[0])
        {
            case "build_toml":
                var result = Build(args[1..]);
                Environment.Exit(result);
            break;

            case "lsp":
                Environment.Exit(Lsp.TqLanguageServer.Run(args[1..]));
            break;
        }
        
        Environment.Exit(1);
    }

    /// <summary>`--dump-ir` writes the IR of each Tq module as text, after type checking, in `.tq-cache/debug`.</summary>
    const string DumpIrOption = "--dump-ir";

    /// <summary>`--debug` marks the assemblies as built for debugging: the JIT does not optimize them, and a debugger stops in them.</summary>
    const string DebugOption = "--debug";

    static int Build(string[] allArgs)
    {
        var dumpIr = false;
        var debug = false;
        var args = new List<string>();
        foreach (var argument in allArgs)
        {
            if (argument == DebugOption) debug = true;
            else if (argument == DumpIrOption) dumpIr = true;
            else args.Add(argument);
        }

        // The build file is the first argument that is not an option, or `./build.toml`.
        var manifestFile = Path.GetFullPath(args.Count > 0 ? args[0] : "./build.toml");
        if (!File.Exists(manifestFile))
        {
            throw new FileNotFoundException(
                args.Count > 0
                    ? $"Build file not found in path '{manifestFile}'."
                    : $"File not found in path '{manifestFile}'. Pass the path of a build file, or run from a directory that has a build.toml.",
                manifestFile);
        }

        // What the compiler keeps between builds, and the dumps, live next to the build file.
        var cache = CacheDirectory.Of(manifestFile);
        string? dumpDirectory = dumpIr ? cache.Debug : null;

        // The paths inside the build file are relative to the directory of the file, wherever the compiler is run from.
        Directory.SetCurrentDirectory(Path.GetDirectoryName(manifestFile)!);
        
        // What the compiler creates for Std (the primitive types), next to the dumps of the modules.
        if (dumpDirectory != null) DumpMembers(CompilerStd.Module, CompilerStd.ModuleName, dumpDirectory, "compiler");

        var manifest = ParseManifest(manifestFile);
        var modulesDictionary = manifest.Modules.ToDictionary(e => e.Name);

        foreach (var (_, module) in modulesDictionary)
        {
            for (var i = 0; i < module.Dependencies.Count; i++)
            {
                if (module.Dependencies[i] is not ModuleReference moduleReference) continue;
                if (!modulesDictionary.TryGetValue(moduleReference.Name, out var dep))
                    throw new Exception($"Module '{moduleReference.Name}' not found.");
                module.Dependencies[i] = new ModuleReference(moduleReference.Name, dep);
            }
        }

        var buildPlanner = new BuildPlanner();
        var order = buildPlanner.CreateOrder(modulesDictionary, manifest.Project!.Root);
        Dictionary<ModuleDefinition, IModule> map = []; 
        DiagnosticBag diagnostics = new();
        List<(IModule Module, string Name)> tqModules = [];
        List<IModule> dotnetModules = [];
        List<string> bundledAssemblies = [];
        
        foreach (var moduleDescriptor in order)
        {
            switch (moduleDescriptor.Type)
            {
                case "dotnet":
                    var dotnetAssemblies = DotnetDependencies.Expand(moduleDescriptor, manifest, cache);
                    bundledAssemblies.AddRange(DotnetDependencies.Bundled(dotnetAssemblies));
                    var dotnetModule = BuildDotnetModule(moduleDescriptor, dotnetAssemblies, cache);
                    map.Add(moduleDescriptor, dotnetModule);
                    dotnetModules.Add(dotnetModule);
                    if (dumpDirectory != null) DumpMembers(dotnetModule, moduleDescriptor.Name, dumpDirectory);
                break;

                case "tq":
                case null:
                {
                    var module = BuildTqModule(moduleDescriptor, diagnostics);
                    // With syntax errors there is nothing reliable to check: the build ends here.
                    if (module == null)
                    {
                        PrintDiagnostics(diagnostics);
                        return 1;
                    }
                    // The Std of the project is merged with the one the compiler creates.
                    var view = moduleDescriptor.Name == CompilerStd.ModuleName
                        ? SemanticAnalyser.MergeStd(module, diagnostics, Tqc.Dotnet.Runtime.RuntimeStd.Build(Tqc.Dotnet.Runtime.ProcessedRuntime.Load(cache)), Tqc.Dotnet.Runtime.RuntimeStd.WeakPaths(Tqc.Dotnet.Runtime.ProcessedRuntime.Load(cache)))
                        : module;
                    map.Add(moduleDescriptor, view);
                    var dependencies = 
                            moduleDescriptor.Dependencies
                            .OfType<ModuleReference>()
                            .Select(reference => reference.Definition)
                            .Select(definition => map[definition]);

                    var dependenciesArray = dependencies as IModule[] ?? dependencies.ToArray();
                    SemanticAnalyser.BindReferences(module, view, dependenciesArray, diagnostics);
                    SemanticAnalyser.TypeCheck(module, dependenciesArray, diagnostics, AbiOf(manifest.Project.Target));
                    tqModules.Add((module, moduleDescriptor.Name));

                    // Written even when there are errors: that is when it is most useful.
                    if (dumpDirectory != null) DumpIr(module, moduleDescriptor.Name, dumpDirectory);
                } break;
                
                default: throw new Exception($"Unknown module type: {moduleDescriptor.Type}"); 
            }
        }
        
        // `target = "dotnet"` compiles each Tq module to an assembly in `out-dir`, if the code has no errors.
        if (!diagnostics.HasErrors && manifest.Project.Target == "dotnet")
        {
            var outDirectory = Path.Combine(Path.GetDirectoryName(manifestFile)!, manifest.OutDirectory ?? ".tq-out");
            EmitDotnet(tqModules, dotnetModules, manifest.Project.Root, outDirectory, debug, diagnostics, bundledAssemblies, cache);
        }

        // `target = "rust"` writes each Tq module as a crate of safe Rust in `out-dir` and compiles the entry one with `rustc`: what `rustc`
        // refuses is reported at the place of the Tq.
        if (!diagnostics.HasErrors && manifest.Project.Target == "rust")
        {
            var outDirectory = Path.Combine(Path.GetDirectoryName(manifestFile)!, manifest.OutDirectory ?? ".tq-out");
            var rust = new RustBackend(diagnostics);
            foreach (var (module, name) in tqModules) rust.Emit(module, name, isEntry: name == manifest.Project.Root);
            if (!diagnostics.HasErrors)
            {
                rust.Write(outDirectory);
                if (!diagnostics.HasErrors) Console.WriteLine($"EMITTED {tqModules.Count} crate(s) to {outDirectory}");
            }
        }

        PrintDiagnostics(diagnostics);
        return diagnostics.HasErrors ? 1 : 0;
    }

    /// <summary>
    /// What the backend of the target says about the sizes of `int`, `iptr` and the like. The target is the name of the backend,
    /// maybe followed by more about it (`llvm-x86`): the backend is what comes before the first `-`.
    /// </summary>
    internal static TargetAbi AbiOf(string? target) => target?.Split('-')[0] switch
    {
        "dotnet" => CecilBackend.Abi,
        "rust" => RustBackend.Abi,
        _ => TargetAbi.Unknown,
    };

    static void EmitDotnet(
        List<(IModule Module, string Name)> modules,
        List<IModule> dotnetModules,
        string root,
        string outDirectory,
        bool debug,
        DiagnosticBag diagnostics,
        IEnumerable<string> bundledAssemblies,
        CacheDirectory? cache = null
    )
    {
        var backend = new CecilBackend(diagnostics) { Debuggable = debug, Cache = cache };
        foreach (var dotnetModule in dotnetModules) backend.AddDotnetModule(dotnetModule);
        foreach (var (module, name) in modules) backend.Emit(module, name, isEntry: name == root);

        if (diagnostics.HasErrors) return;

        backend.Write(outDirectory);
        CopyAssemblies(bundledAssemblies, outDirectory);
        Console.WriteLine($"EMITTED {modules.Count} module(s) to {outDirectory}");
    }

    /// <summary>The assemblies that are not from the framework go beside the ones of the program: the runtime looks for them there.</summary>
    static void CopyAssemblies(IEnumerable<string> assemblies, string outDirectory)
    {
        Directory.CreateDirectory(outDirectory);
        foreach (var assembly in assemblies.Distinct())
        {
            var destination = Path.Combine(outDirectory, Path.GetFileName(assembly));
            if (Path.GetFullPath(destination) == assembly) continue;
            File.Copy(assembly, destination, overwrite: true);
            Console.WriteLine($"COPIED {Path.GetFileName(assembly)}");
        }
    }

    /// <summary>Members of a module that is not Tq: `Name.tqir` is the one of the Tq module, so these are `Name.dotnet.tqir`.</summary>
    static void DumpMembers(IModule module, string name, string directory, string suffix = "dotnet")
    {
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, $"{name}.{suffix}.tqir");
        File.WriteAllText(file, SemanticAnalyser.DumpMembers(module, name));
        Console.WriteLine($"DUMPED {name} members to {Path.GetFullPath(file)}");
    }

    static void DumpIr(IModule module, string name, string directory)
    {
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, name + ".tqir");
        File.WriteAllText(file, SemanticAnalyser.DumpIr(module, name));
        Console.WriteLine($"DUMPED {name} IR to {Path.GetFullPath(file)}");
    }

    static IModule? BuildTqModule(ModuleDefinition module, DiagnosticBag diagnostics)
    {
        Console.WriteLine($"COMPILING {module.Name}...");
        
        if (!module.ExtraFields.TryGetValue("path", out var pathobj) || pathobj is not string path)
            throw new UnreachableException($"Expected 'path' field with value string inside '{module.Name}' module");

        var tree = DirectoryParser.BuildTree(path, module.Name);
        var errorsBefore = diagnostics.Count;
        var moduleRoot = ParseNamespaceRecursively(tree, diagnostics);
        if (diagnostics.Count > errorsBefore) return null;
        var syntaxModuleContainer = new SyntaxModuleContainer(module.Name, moduleRoot);
        var m = SemanticAnalyser.Resolve(syntaxModuleContainer);
        CollectSyntaxDiagnostics(moduleRoot, diagnostics);
        
        Console.WriteLine($"PARSED {module.Name}");
        return m;
    }

    /// <summary>TreeLower errors live in each file's tree; gather them into the build report.</summary>
    internal static void CollectSyntaxDiagnostics(SyntaxNamespaceContainer container, DiagnosticBag target)
    {
        foreach (var tree in container.Trees)
        foreach (var diagnostic in tree.Diagnostics)
            if (diagnostic is CompilationError error)
                target.ReportError(error);

        foreach (var child in container.Namespaces) CollectSyntaxDiagnostics(child, target);
    }

    static void PrintDiagnostics(DiagnosticBag diagnostics)
    {
        foreach (var diagnostic in diagnostics)
        {
            var sb = new StringBuilder();
            var where = diagnostic is CompilationError { Location: { } location }
                ? $"{location}"
                : "";

            sb.Append("\e[31m┌ ").Append("error:\e[0m ").AppendLine(where);
            var diagnosticLines = diagnostic.Message.Split(Environment.NewLine);

            if (diagnosticLines.Length == 1)
            {
                sb.Append("\e[31m└\e[0m ").Append(diagnosticLines[0]);
            }
            else
            {
                foreach (var line in diagnosticLines[..^1])
                    sb.Append("\e[31m│\e[0m ").AppendLine(line);
                
                sb.Append("\e[31m└\e[0m ").Append(diagnosticLines[^1]);
            }

            Console.Error.WriteLine(sb.ToString());
        }

        if (diagnostics.HasErrors) Console.Error.WriteLine($"{diagnostics.Count} error(s)");
    }

    static IModule BuildDotnetModule(ModuleDefinition module, DotnetAssemblyReference[] assemblies, CacheDirectory cache)
    {
        var m = DotnetSemanticAnalyser.AnalyseDotnetModule(module.Name, assemblies, cache);
        Console.WriteLine($"PARSED {module.Name}");
        return m;
    }
    
    
    internal static class DirectoryParser
    {
        private const string Extension = "*.tq"; 
        
        // Entries that do not match are ignored (see "Naming Limitations" in the language reference).
        private static readonly Regex ValidDirectoryName = new("^[a-zA-Z_][a-zA-Z0-9_]*$", RegexOptions.Compiled);
        private static readonly Regex ValidFileName = new(@"^[a-zA-Z_][a-zA-Z0-9_.]*\.tq$", RegexOptions.Compiled);
        
        public static NamespaceNode BuildTree(string rootPath, string moduleName)
        {
            var rootInfo = new DirectoryInfo(Path.GetFullPath(rootPath));
            if (!rootInfo.Exists) throw new DirectoryNotFoundException($"Directory in path '{rootPath}' not found");
            
            var rootNode = new NamespaceNode(rootInfo.Name, moduleName);
            PopulateNode(rootNode, rootInfo, moduleName);
            return rootNode;
        }
        private static void PopulateNode(NamespaceNode node, DirectoryInfo dirInfo, string currentNamespace)
        {
            foreach (var file in dirInfo.GetFiles(Extension))
            {
                if (!ValidFileName.IsMatch(file.Name)) continue;
                node.Files.Add(new SourceFile(file.FullName));
            }
            
            foreach (var subDir in dirInfo.GetDirectories())
            {
                if (subDir.Name is "bin" or "obj" || !ValidDirectoryName.IsMatch(subDir.Name)) 
                    continue;
                
                var nextNamespace = string.IsNullOrEmpty(currentNamespace) 
                    ? subDir.Name 
                    : $"{currentNamespace}.{subDir.Name}";

                var childNode = new NamespaceNode(subDir.Name, nextNamespace);
                node.SubNamespaces.Add(childNode);
            
                PopulateNode(childNode, subDir, nextNamespace);
            }
        }
    }
    
    static SyntaxNamespaceContainer ParseNamespaceRecursively(NamespaceNode node, DiagnosticBag diagnostics) =>
        ParseNamespaceRecursively(node, diagnostics, File.ReadAllText);

    /// <summary>`readFile` gives the text of a file: the language server answers with what the editor has, saved or not.</summary>
    internal static SyntaxNamespaceContainer ParseNamespaceRecursively(NamespaceNode node, DiagnosticBag diagnostics, Func<string, string> readFile, (string File, int Line, int Column)? cursor = null)
    {
        var container = new SyntaxNamespaceContainer(node.Name);
        
        foreach (var file in node.Files)
        {
            var parser = new Parser(diagnostics);
            var sourceText = readFile(file.FilePath);
            var syntaxTree = parser.Parse(file.FilePath, sourceText,
                cursor is { } at && SamePath(at.File, file.FilePath) ? (at.Line, at.Column) : null);
            container.Trees.Add(syntaxTree);
        }
        
        foreach (var subNamespace in node.SubNamespaces)
            container.Namespaces.Add(ParseNamespaceRecursively(subNamespace, diagnostics, readFile, cursor));

        container.Namespaces.TrimExcess();
        container.Trees.TrimExcess();
        return container;
    }
    private static bool SamePath(string a, string b) => Path.GetFullPath(a) == Path.GetFullPath(b);

    internal static BuildManifest ParseManifest(string manifestPath) => TomlBuild.Load(manifestPath);
    
}
