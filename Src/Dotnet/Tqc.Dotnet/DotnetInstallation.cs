namespace Tqc.Dotnet;

/// <summary>A .NET runtime that is installed: `Microsoft.NETCore.App` at `&lt;root&gt;/shared/Microsoft.NETCore.App/&lt;Version&gt;`.</summary>
/// <param name="Root">The installation (`/usr/lib/dotnet`).</param>
/// <param name="Version">The name of the folder of the runtime, as the runtime configuration spells it (`10.0.15`, `11.0.0-rc.3.26522.148`).</param>
public sealed record DotnetRuntime(string Root, string Version)
{
    /// <summary>The number of the version, without what a preview adds (`11.0.0`).</summary>
    public Version Number { get; } = DotnetInstallation.ParseVersion(Version) ?? new Version();

    public bool IsPrerelease => Version.Contains('-');

    /// <summary>`net10.0`: the target framework of what runs on this runtime.</summary>
    public string TargetFramework => $"net{Number.Major}.0";
}

/// <summary>
/// Which .NET the programs that the compiler makes are for: the newest runtime that is installed (not older than 10), so they run with
/// what the machine has, and the reference assemblies they are compiled against are of that same major version.
/// </summary>
public static class DotnetInstallation
{
    /// <summary>The oldest major version of .NET that programs can be made for.</summary>
    public const int MinimumMajor = 10;

    private static DotnetRuntime? _newest;
    private static bool _searched;

    /// <summary>The newest runtime that can be found, null if none is: none of the installations has a runtime of <see cref="MinimumMajor"/> or newer.</summary>
    public static DotnetRuntime? NewestRuntime
    {
        get
        {
            if (_searched) return _newest;

            _newest = Runtimes().OrderByDescending(runtime => runtime.Number).ThenBy(runtime => runtime.IsPrerelease)
                .ThenByDescending(runtime => runtime.Version, StringComparer.Ordinal).FirstOrDefault();
            _searched = true;
            return _newest;
        }
    }

    /// <summary>
    /// The major version of .NET that is the target: the one of the newest runtime, or, where there is none (a machine that only has the
    /// reference assemblies), the newest of those.
    /// </summary>
    public static int TargetMajor => NewestRuntime?.Number.Major
        ?? ReferencePackVersions().Select(pack => pack.Number.Major).DefaultIfEmpty(MinimumMajor).Max();

    /// <summary>`net10.0`, `net11.0`...</summary>
    public static string TargetFramework => $"net{TargetMajor}.0";

    /// <summary>
    /// The version that the runtime configuration of a program asks for: exactly the one that is installed (a release would not find a preview
    /// of its own version); `10.0.0` when no runtime was found, which any `10.0.x` satisfies.
    /// </summary>
    public static string RuntimeVersion => NewestRuntime?.Version ?? $"{TargetMajor}.0.0";

    /// <summary>`11.0.0-rc.3` is 11.0.0; null for what is not a version.</summary>
    internal static Version? ParseVersion(string name) => System.Version.TryParse(name.Split('-')[0], out var version) ? version : null;

    /// <summary>The installations that can be found: `DOTNET_ROOT`, the one the compiler is running on, and the usual places of each system.</summary>
    internal static IEnumerable<string> Roots()
    {
        var roots = new List<string?>
        {
            Environment.GetEnvironmentVariable("DOTNET_ROOT"),
            Environment.GetEnvironmentVariable("DOTNET_ROOT(x86)"),
        };

        // .../dotnet/shared/Microsoft.NETCore.App/<version>/ : three levels up is the installation.
        try
        {
            var runtime = System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory()
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            roots.Add(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(runtime))));
        }
        catch (Exception exception) when (exception is ArgumentException or PathTooLongException) { }

        roots.Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) is { Length: > 0 } programFiles
            ? Path.Combine(programFiles, "dotnet") : null);
        roots.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet"));
        roots.AddRange(["/usr/share/dotnet", "/usr/lib/dotnet", "/usr/local/share/dotnet", "/opt/dotnet"]);

        var seen = new HashSet<string>();
        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;

            string full;
            try { full = Path.GetFullPath(root); }
            catch (Exception exception) when (exception is ArgumentException or PathTooLongException or NotSupportedException) { continue; }

            if (seen.Add(full) && Directory.Exists(full)) yield return full;
        }
    }

    /// <summary>The runtimes of every installation whose major version can be a target.</summary>
    private static IEnumerable<DotnetRuntime> Runtimes()
    {
        foreach (var root in Roots())
        {
            var shared = Path.Combine(root, "shared", "Microsoft.NETCore.App");
            if (!Directory.Exists(shared)) continue;

            foreach (var directory in Directory.GetDirectories(shared))
            {
                var runtime = new DotnetRuntime(root, Path.GetFileName(directory));
                if (runtime.Number.Major >= MinimumMajor) yield return runtime;
            }
        }
    }

    /// <summary>The reference assemblies of every installation whose major version can be a target.</summary>
    private static IEnumerable<(string Directory, Version Number)> ReferencePackVersions()
    {
        foreach (var root in Roots())
        {
            var packs = Path.Combine(root, "packs", "Microsoft.NETCore.App.Ref");
            if (!Directory.Exists(packs)) continue;

            foreach (var directory in Directory.GetDirectories(packs))
                if (ParseVersion(Path.GetFileName(directory)) is { } number && number.Major >= MinimumMajor)
                    yield return (directory, number);
        }
    }

    /// <summary>
    /// `packs/Microsoft.NETCore.App.Ref/&lt;version&gt;/ref/net&lt;x&gt;` of the target, newest first. The packs of a newer major version than the
    /// target are left out: a program cannot use what the runtime it will run on does not have.
    /// </summary>
    public static IEnumerable<string> ReferenceAssemblyDirectories()
    {
        var target = TargetMajor;

        foreach (var (pack, _) in ReferencePackVersions().Where(pack => pack.Number.Major <= target)
                     .OrderByDescending(pack => pack.Number.Major == target)
                     .ThenByDescending(pack => pack.Number))
        {
            var reference = Path.Combine(pack, "ref");
            if (!Directory.Exists(reference)) continue;

            foreach (var framework in Directory.GetDirectories(reference).OrderByDescending(name => Path.GetFileName(name)))
                yield return framework;
        }
    }
}
