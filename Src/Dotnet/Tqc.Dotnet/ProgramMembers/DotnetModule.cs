using Mono.Cecil;
using Tqc.IR.ProgramMembers;

namespace Tqc.Dotnet.ProgramMembers;

public class DotnetModule : IModule
{
    private AssemblyDefinition[]? _assemblies;

    /// <summary>
    /// The assemblies of the module. For a module read from the cache they are only opened when someone asks (the backend, to
    /// reference them): what the analysis needs is in the cache.
    /// </summary>
    public AssemblyDefinition[] Assemblies
    {
        get => _assemblies ??= AssemblyLoader?.Invoke() ?? [];
        init => _assemblies = value;
    }

    internal Func<AssemblyDefinition[]>? AssemblyLoader { get; init; }

    public DotnetNamespace RootNamespace { get; init; }
    INamespace IModule.RootNamespace => RootNamespace;
}
