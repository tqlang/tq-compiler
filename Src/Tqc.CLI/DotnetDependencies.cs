using Tqc.Build.Model;
using Tqc.Dotnet;
using Tqc.Incremental;
using Tqc.Nuget;

namespace Tqc.CLI;

/// <summary>What a module `dotnet` of the build file is made of: the assemblies by name or by path, and the packages of NuGet.</summary>
internal static class DotnetDependencies
{
    /// <summary>Where the packages are unpacked.</summary>
    public static string PackagesDirectory(CacheDirectory cache) => Path.Combine(cache.Root, "packages");

    /// <summary>
    /// The assemblies of the module. A `nuget : Name` is replaced by the assemblies (by path) of the package and of the packages
    /// it depends on, downloaded if they are not in <c>.tq-cache/packages</c> yet, except the ones the framework already has.
    /// </summary>
    public static DotnetAssemblyReference[] Expand(ModuleDefinition module, BuildManifest manifest, CacheDirectory cache)
    {
        var assemblies = new List<DotnetAssemblyReference>();
        var requests = new List<NugetRequest>();

        foreach (var dependency in module.Dependencies)
        {
            switch (dependency)
            {
                case DotnetAssemblyReference assembly: assemblies.Add(assembly); break;

                case NugetReference reference:
                    var package = manifest.NugetPackages.FirstOrDefault(
                            candidate => string.Equals(candidate.Name, reference.Name, StringComparison.OrdinalIgnoreCase))
                        ?? throw new Exception($"The module '{module.Name}' uses the package '{reference.Name}', that has no '[[nuget]]' in the build file.");
                    requests.Add(new NugetRequest(package.Name, package.Version, package.Source));
                break;
            }
        }

        if (requests.Count == 0) return [.. assemblies];

        IReadOnlyList<RestoredPackage> restored;
        try { restored = new NugetRestorer(PackagesDirectory(cache), DotnetInstallation.TargetFramework, providedByFramework: DotnetSemanticAnalyser.IsFrameworkAssembly).Restore(requests); }
        catch (NugetException exception) { throw new Exception($"Module '{module.Name}': {exception.Message}", exception); }

        foreach (var package in restored)
        foreach (var path in package.Assemblies)
        {
            if (DotnetSemanticAnalyser.IsFrameworkAssembly(Path.GetFileNameWithoutExtension(path))) continue;
            if (assemblies.Any(existing => existing.Name == path)) continue;
            assemblies.Add(new DotnetAssemblyReference(path, new Version(0, 0, 0, 0)));
        }
        return [.. assemblies];
    }

    /// <summary>
    /// The assemblies of a program that are not from the framework: the ones given by path and the ones of the packages. They are
    /// copied with the program, which finds them beside it.
    /// </summary>
    public static IEnumerable<string> Bundled(IEnumerable<DotnetAssemblyReference> assemblies) =>
        assemblies.Where(assembly => File.Exists(assembly.Name)).Select(assembly => Path.GetFullPath(assembly.Name));
}
