using Tqc.Build.Model;
using Tqc.Diagnostics;
using Tqc.Dotnet;
using Tqc.Lsp.Protocol;
using Tqc.IR.ProgramMembers;
using Tqc.IR.ProgramMembers.Primitive;
using Tqc.Semantics;
using Tqc.Syntax;

namespace Tqc.CLI.Lsp;

/// <param name="Diagnostics">What is wrong with the project.</param>
/// <param name="Tokens">The semantic tokens of each file (by full path); empty when the syntax has errors.</param>
/// <param name="Files">The files (by full path) of the modules of the project, even when they have syntax errors.</param>
/// <param name="Index">The outline, the declarations and the uses of names of each file; empty when the syntax has errors.</param>
internal sealed record AnalysisResult(DiagnosticBag Diagnostics, Dictionary<string, SemanticToken[]> Tokens, Dictionary<string, FileIndex> Index, HashSet<string> Files);

/// <summary>
/// What `build_toml` does up to the end of the type checking, with no output: parses the modules of a project and reports what is
/// wrong with them. The text of the files comes from the editor when it has them open.
/// </summary>
internal sealed class ProjectAnalyser
{
    // Reading the assemblies of a dotnet module is slow and what it gives does not change with the code, so it is done once.
    private readonly Dictionary<string, IModule> _dotnetModules = [];

    /// <summary>`readFile` gives the text of a Tq file. Throws when the build file cannot be read.</summary>
    public AnalysisResult Analyse(string manifestFile, Func<string, string> readFile)
    {
        var recorder = new ReferenceRecorder();
        ReferenceRecorder.Current = recorder;
        try { return Analyse(manifestFile, readFile, recorder); }
        finally { ReferenceRecorder.Current = null; }
    }

    /// <summary>
    /// The members that can be written after the `.` at the cursor of a file, the way `Analyse` reads the project: the member
    /// being typed is a marker for the parser (and `Members` is null if the cursor is not after a `.` that has members).
    /// </summary>
    public CompletionRecorder Complete(string manifestFile, Func<string, string> readFile, string file, int line, int column)
    {
        var references = new ReferenceRecorder();
        var completion = new CompletionRecorder();
        ReferenceRecorder.Current = references;
        CompletionRecorder.Current = completion;
        try { Analyse(manifestFile, readFile, references, (file, line, column)); }
        finally { ReferenceRecorder.Current = null; CompletionRecorder.Current = null; }
        return completion;
    }

    private AnalysisResult Analyse(string manifestFile, Func<string, string> readFile, ReferenceRecorder recorder,
        (string File, int Line, int Column)? cursor = null)
    {
        // The paths in the build file are relative to its directory.
        Directory.SetCurrentDirectory(Path.GetDirectoryName(manifestFile)!);

        var manifest = Program.ParseManifest(manifestFile);
        var definitions = manifest.Modules.ToDictionary(module => module.Name);

        foreach (var (_, module) in definitions)
        for (var i = 0; i < module.Dependencies.Count; i++)
        {
            if (module.Dependencies[i] is not ModuleReference reference) continue;
            if (!definitions.TryGetValue(reference.Name, out var dependency))
                throw new Exception($"Module '{reference.Name}' not found.");
            module.Dependencies[i] = new ModuleReference(reference.Name, dependency);
        }

        var order = new BuildPlanner().CreateOrder(definitions, manifest.Project!.Root);
        var diagnostics = new DiagnosticBag();
        Dictionary<ModuleDefinition, IModule> map = [];
        List<SyntaxNamespaceContainer> roots = [];
        HashSet<string> files = [];

        foreach (var definition in order)
        {
            switch (definition.Type)
            {
                case "dotnet":
                    if (!_dotnetModules.TryGetValue(definition.Name, out var dotnetModule))
                    {
                        dotnetModule = DotnetSemanticAnalyser.AnalyseDotnetModule(
                            definition.Name, DotnetDependencies.Expand(definition, manifest, Tqc.Incremental.CacheDirectory.Of(manifestFile)),
                            Tqc.Incremental.CacheDirectory.Of(manifestFile));
                        _dotnetModules[definition.Name] = dotnetModule;
                    }
                    map.Add(definition, dotnetModule);
                break;

                case "tq":
                case null:
                {
                    var module = Parse(definition, diagnostics, readFile, cursor, out var root);
                    foreach (var file in FilesOf(root)) files.Add(Path.GetFullPath(file));
                    // With syntax errors there is nothing reliable to check.
                    if (module == null) return new AnalysisResult(diagnostics, [], [], files);
                    roots.Add(root);

                    var view = definition.Name == CompilerStd.ModuleName ? MergeStdWithRuntime(module, diagnostics, manifestFile) : module;
                    map.Add(definition, view);

                    var dependencies = definition.Dependencies
                        .OfType<ModuleReference>()
                        .Select(reference => map[reference.Definition])
                        .ToArray();

                    SemanticAnalyser.BindReferences(module, view, dependencies, diagnostics);
                    SemanticAnalyser.TypeCheck(module, dependencies, diagnostics, Program.AbiOf(manifest.Project.Target));
                } break;

                default: throw new Exception($"Unknown module type: {definition.Type}");
            }
        }

        var tokens = new Dictionary<string, SemanticToken[]>();
        foreach (var root in roots)
            foreach (var (file, fileTokens) in SemanticTokenCollector.Collect(root, recorder))
                tokens[file] = fileTokens;

        return new AnalysisResult(diagnostics, tokens, new SymbolCollector(readFile).Collect(roots, recorder), files);
    }

    private static IEnumerable<string> FilesOf(SyntaxNamespaceContainer container) =>
        container.Trees.Select(tree => tree.FilePath).Concat(container.Namespaces.SelectMany(FilesOf));

    private static IModule? Parse(ModuleDefinition definition, DiagnosticBag diagnostics, Func<string, string> readFile,
        (string File, int Line, int Column)? cursor, out SyntaxNamespaceContainer root)
    {
        root = null!;
        if (!definition.ExtraFields.TryGetValue("path", out var value) || value is not string path)
            throw new Exception($"Expected a 'path' field with a string inside the module '{definition.Name}'");

        var tree = Program.DirectoryParser.BuildTree(path, definition.Name);
        var before = diagnostics.Count;
        root = Program.ParseNamespaceRecursively(tree, diagnostics, readFile, cursor);
        if (diagnostics.Count > before) return null;

        var module = SemanticAnalyser.Resolve(new SyntaxModuleContainer(definition.Name, root));
        Program.CollectSyntaxDiagnostics(root, diagnostics);
        return module;
    }

    private static IModule MergeStdWithRuntime(IModule module, DiagnosticBag diagnostics, string manifestFile)
    {
        var runtime = Tqc.Dotnet.Runtime.ProcessedRuntime.Load(Tqc.Incremental.CacheDirectory.Of(manifestFile));
        return SemanticAnalyser.MergeStd(module, diagnostics, Tqc.Dotnet.Runtime.RuntimeStd.Build(runtime),
            Tqc.Dotnet.Runtime.RuntimeStd.WeakPaths(runtime));
    }
}
