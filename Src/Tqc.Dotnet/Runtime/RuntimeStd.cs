using Tqc.Dotnet.ModuleBuilder;
using Mono.Cecil;
using Tqc.Dotnet.ModuleBuilder;
using Tqc.IR.ProgramMembers;

namespace Tqc.Dotnet.Runtime;

/// <summary>
/// What `Tq.Runtime` gives to the `Std` module: the types of `Tq.Std.*` that say what they are in Tq, with the namespaces of the
/// `Std` (`Tq.Std.Memory` is `Std.Memory`) and the names that the attributes asked for. It is merged with the `Std` of the
/// compiler and the one of the project (see StdMerger).
/// </summary>
public static class RuntimeStd
{
    public const string Prefix = "Tq.Std";

    /// <summary>
    /// The members of the runtime that link weakly, as the path they have in `Std` (`Std.Io.Stream`, `Std.Memory.Unsafe.alignOf`): a
    /// member of the module that is built from the assembly carries no attribute, so this is how the merge learns of them.
    /// </summary>
    public static HashSet<string> WeakPaths(ProcessedRuntime runtime)
    {
        HashSet<string> paths = [];
        foreach (var id in runtime.Manifest.Weak)
        {
            var separator = id.IndexOf("::", StringComparison.Ordinal);
            string type, member = "";
            if (separator < 0) type = id;
            else
            {
                type = id[(id.LastIndexOf(' ', separator) + 1)..separator];
                var end = id.IndexOf('(', separator);
                member = id[(separator + 2)..(end < 0 ? id.Length : end)];
            }

            if (!type.StartsWith(Prefix + '.')) continue;

            var parts = type[(Prefix.Length + 1)..].Split('.', '/').Select(part => part.Contains('`') ? part[..part.IndexOf('`')] : part);
            paths.Add("Std." + string.Join('.', member == "" ? parts : [..parts, member]));
        }
        return paths;
    }

    public static IModule Build(ProcessedRuntime runtime)
    {
        var resolver = new DefaultAssemblyResolver();
        DotnetSemanticAnalyser.ConfigureResolver(resolver);

        var assembly = AssemblyDefinition.ReadAssembly(new MemoryStream(runtime.Assembly),
            new ReaderParameters { AssemblyResolver = resolver, InMemory = true });

        return new DotnetModuleBuilder([assembly], new DotnetModuleFilter(Prefix, runtime.Manifest.IsHidden, runtime.Manifest.RoleOf("Slice"), runtime.Manifest.IsOutResult, runtime.Manifest.SizedOf, runtime.Manifest.OperatorOf, runtime.Manifest.RoleOf("Range"))).Build("Std");
    }
}
