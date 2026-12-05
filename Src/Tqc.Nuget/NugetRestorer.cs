using System.IO.Compression;
using System.Xml.Linq;

namespace Tqc.Nuget;

/// <summary>What a package asked for: a package and the version (or range) of it.</summary>
public sealed record NugetRequest(string Name, string Version, string? Source = null);

/// <summary>A package that was restored: where it is, and the assemblies of it that a program of the target uses.</summary>
public sealed record RestoredPackage(string Name, string Version, string Directory, IReadOnlyList<string> Assemblies);

public sealed class NugetException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Downloads packages and the packages they depend on, and unpacks them under <c>directory/&lt;name&gt;/&lt;version&gt;</c>. A package
/// already unpacked is not downloaded again. The source is the flat container of a server of NuGet (<c>https://api.nuget.org/v3-flatcontainer</c>, the
/// default) or a folder with the <c>.nupkg</c> files.
/// A package that depends on one the framework already has (`providedByFramework`) does not download it.
/// Of what a package depends on, the version is the least that it accepts; if two packages ask for versions of the same one, the greater of them.
/// </summary>
public sealed class NugetRestorer(string directory, string? targetFramework = null, Func<string, bool>? providedByFramework = null)
{
    /// <summary>The runtime the packages are chosen for (`net10.0`...): the one that is asked for, or the oldest one that programs are made for.</summary>
    private readonly string _targetFramework = targetFramework ?? TargetFramework.Default;

    public const string DefaultSource = "https://api.nuget.org/v3-flatcontainer";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(2) };

    /// <summary>The packages (the ones asked for, and the ones they depend on) in the order of their names.</summary>
    public IReadOnlyList<RestoredPackage> Restore(IEnumerable<NugetRequest> roots)
    {
        var chosen = new Dictionary<string, (string Name, NugetVersion Version, string? Source)>(StringComparer.OrdinalIgnoreCase);
        var pending = new Queue<(string Name, NugetVersion Version, string? Source, bool Flexible)>();

        foreach (var root in roots) pending.Enqueue((root.Name, NugetVersion.Parse(root.Version), root.Source, false));

        var restored = new Dictionary<string, RestoredPackage>(StringComparer.OrdinalIgnoreCase);
        while (pending.Count > 0)
        {
            var (name, version, source, flexible) = pending.Dequeue();

            // Already there, with this version or a greater one: nothing to do.
            if (chosen.TryGetValue(name, out var existing) && existing.Version.CompareTo(version) >= 0) continue;

            // What a package depends on is the least version that it accepts: if the server has not that one, the next.
            if (flexible && !Exists(name, version, source ?? DefaultSource))
            {
                version = LowestFrom(name, version, source ?? DefaultSource);
                if (chosen.TryGetValue(name, out existing) && existing.Version.CompareTo(version) >= 0) continue;
            }
            chosen[name] = (name, version, source);

            var folder = Unpack(name, version, source);
            restored[name] = new RestoredPackage(name, version.Text, folder, AssembliesOf(folder));

            foreach (var (dependency, range) in DependenciesOf(folder))
            {
                // The packages of the framework itself (`System.Runtime`...) are not downloaded: the runtime has them.
                if (providedByFramework?.Invoke(dependency) == true) continue;

                var minimum = NugetVersion.MinimumOf(range)
                    ?? throw new NugetException($"The package '{name}' {version} depends on '{dependency}' in a version range with no lower limit ('{range}').");
                pending.Enqueue((dependency, minimum, source, true));
            }
        }

        return [.. restored.Values.OrderBy(package => package.Name, StringComparer.OrdinalIgnoreCase)];
    }

    // ── Versions ─────────────────────────────────────────────────────────────────────

    private bool Exists(string name, NugetVersion version, string source)
    {
        // Already unpacked, or in the source.
        if (File.Exists(Path.Combine(directory, name.ToLowerInvariant(), version.Text.ToLowerInvariant(), ".tq-restored"))) return true;
        return VersionsIn(name, source, exact: version).Any();
    }

    private NugetVersion LowestFrom(string name, NugetVersion minimum, string source)
    {
        // The ones already unpacked count too: with them there is no need to reach the source (an offline build works).
        IEnumerable<NugetVersion> available = InstalledVersions(name);
        try { available = available.Concat(VersionsIn(name, source, exact: null)); }
        catch (NugetException) when (available.Any(version => version.CompareTo(minimum) >= 0)) { /* the source is not needed */ }

        var candidates = available.Where(version => version.CompareTo(minimum) >= 0).DistinctBy(version => version.Text).ToList();

        // A release is preferred to a prerelease unless the minimum is itself one.
        var releases = candidates.Where(version => !version.Text.Contains('-')).ToList();
        var pool = releases.Count > 0 || minimum.Text.Contains('-') ? (releases.Count > 0 ? releases : candidates) : candidates;
        if (pool.Count == 0)
            throw new NugetException($"The package '{name}' has no version {minimum} or newer in '{source}'.");
        return pool.Min()!;
    }

    private IEnumerable<NugetVersion> InstalledVersions(string name)
    {
        var folder = Path.Combine(directory, name.ToLowerInvariant());
        if (!Directory.Exists(folder)) return [];

        return Directory.GetDirectories(folder)
            .Where(version => File.Exists(Path.Combine(version, ".tq-restored")))
            .Select(version => NugetVersion.TryParse(Path.GetFileName(version), out var parsed) ? parsed : null)
            .OfType<NugetVersion>().ToList();
    }

    private static IEnumerable<NugetVersion> VersionsIn(string name, string source, NugetVersion? exact)
    {
        var id = name.ToLowerInvariant();

        if (Uri.TryCreate(source, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
        {
            var address = $"{source.TrimEnd('/')}/{id}/index.json";
            string text;
            try
            {
                using var response = Http.GetAsync(address).GetAwaiter().GetResult();
                if (!response.IsSuccessStatusCode) return [];
                text = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
            {
                throw new NugetException($"The versions of '{name}' could not be read from '{address}': {exception.Message}", exception);
            }

            using var document = System.Text.Json.JsonDocument.Parse(text);
            var versions = document.RootElement.TryGetProperty("versions", out var array)
                ? array.EnumerateArray().Select(item => item.GetString()).OfType<string>()
                    .Select(item => NugetVersion.TryParse(item, out var version) ? version : null).OfType<NugetVersion>().ToList()
                : [];
            return exact is null ? versions : versions.Where(version => version.CompareTo(exact) == 0);
        }

        var folder = source.StartsWith("file://", StringComparison.Ordinal) ? new Uri(source).LocalPath : source;
        if (!Directory.Exists(folder)) return [];

        var prefix = name + ".";
        var found = new List<NugetVersion>();
        foreach (var file in Directory.EnumerateFiles(folder, "*.nupkg", SearchOption.AllDirectories))
        {
            var fileName = Path.GetFileNameWithoutExtension(file);
            if (!fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            // `Name.1.2.3`: what is left after the name is the version (a package `Name.Extra` has a letter where the version begins).
            if (NugetVersion.TryParse(fileName[prefix.Length..], out var version)) found.Add(version);
        }
        return exact is null ? found : found.Where(version => version.CompareTo(exact) == 0);
    }

    // ── Download ─────────────────────────────────────────────────────────────────────

    private string Unpack(string name, NugetVersion version, string? source)
    {
        var target = Path.Combine(directory, name.ToLowerInvariant(), version.Text.ToLowerInvariant());
        var marker = Path.Combine(target, ".tq-restored");
        if (File.Exists(marker)) return target;

        var package = Fetch(name, version, source ?? DefaultSource);

        // Unpacked beside it and moved: an interrupted download leaves no half package.
        var temporary = $"{target}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(temporary);
            using (var archive = new ZipArchive(new MemoryStream(package), ZipArchiveMode.Read))
                Extract(archive, temporary);
            File.WriteAllText(Path.Combine(temporary, ".tq-restored"), version.Text);

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            try { Directory.Move(temporary, target); }
            catch (IOException) when (File.Exists(marker)) { /* another build got there first */ }
        }
        catch (InvalidDataException exception)
        {
            throw new NugetException($"The package '{name}' {version} is not a valid .nupkg.", exception);
        }
        finally
        {
            if (Directory.Exists(temporary)) try { Directory.Delete(temporary, true); } catch (IOException) { /* left behind */ }
        }
        return target;
    }

    private static void Extract(ZipArchive archive, string target)
    {
        var root = Path.GetFullPath(target) + Path.DirectorySeparatorChar;
        foreach (var entry in archive.Entries)
        {
            if (entry.FullName.EndsWith('/') || entry.FullName.StartsWith("package/", StringComparison.Ordinal)
                || entry.FullName.StartsWith("_rels/", StringComparison.Ordinal) || entry.FullName == "[Content_Types].xml") continue;

            var destination = Path.GetFullPath(Path.Combine(target, Uri.UnescapeDataString(entry.FullName)));
            if (!destination.StartsWith(root, StringComparison.Ordinal)) throw new InvalidDataException("A file outside of the package.");

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            entry.ExtractToFile(destination, overwrite: true);
        }
    }

    private static byte[] Fetch(string name, NugetVersion version, string source)
    {
        var id = name.ToLowerInvariant();
        var text = version.Text.ToLowerInvariant();

        if (Uri.TryCreate(source, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
        {
            var address = $"{source.TrimEnd('/')}/{id}/{text}/{id}.{text}.nupkg";
            try
            {
                using var response = Http.GetAsync(address).GetAwaiter().GetResult();
                if (!response.IsSuccessStatusCode)
                    throw new NugetException($"The package '{name}' {version} could not be downloaded from '{address}' ({(int)response.StatusCode} {response.ReasonPhrase}).");
                return response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
            {
                throw new NugetException($"The package '{name}' {version} could not be downloaded from '{address}': {exception.Message}", exception);
            }
        }

        // A folder: `<folder>/<name>.<version>.nupkg` or, as the server lays them out, `<folder>/<name>/<version>/<name>.<version>.nupkg`.
        var folder = source.StartsWith("file://", StringComparison.Ordinal) ? new Uri(source).LocalPath : source;
        if (!Directory.Exists(folder)) throw new NugetException($"The source of packages '{source}' does not exist.");

        string[] candidates = [Path.Combine(folder, $"{id}.{text}.nupkg"), Path.Combine(folder, id, text, $"{id}.{text}.nupkg")];
        var file = Directory.EnumerateFiles(folder, "*.nupkg", SearchOption.AllDirectories)
            .FirstOrDefault(path => candidates.Contains(path, StringComparer.OrdinalIgnoreCase)
                || string.Equals(Path.GetFileName(path), $"{name}.{version}.nupkg", StringComparison.OrdinalIgnoreCase)
                || string.Equals(Path.GetFileName(path), $"{id}.{text}.nupkg", StringComparison.OrdinalIgnoreCase));
        return file is null
            ? throw new NugetException($"The package '{name}' {version} was not found in '{folder}'.")
            : File.ReadAllBytes(file);
    }

    // ── What is in a package ─────────────────────────────────────────────────────────

    /// <summary>The `.dll` of the best `lib/&lt;framework&gt;` for the target; none if the package has no code for it.</summary>
    private IReadOnlyList<string> AssembliesOf(string folder)
    {
        var lib = Path.Combine(folder, "lib");
        if (!Directory.Exists(lib)) return [];

        var frameworks = Directory.GetDirectories(lib).Select(Path.GetFileName).Select(name => name!).ToArray();
        var best = TargetFramework.Best(frameworks, _targetFramework);
        if (best is null) return [];

        return [.. Directory.GetFiles(Path.Combine(lib, best), "*.dll")
            .Where(path => !path.EndsWith(".resources.dll", StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.Ordinal)];
    }

    private IEnumerable<(string Name, string Range)> DependenciesOf(string folder)
    {
        var nuspec = Directory.GetFiles(folder, "*.nuspec").FirstOrDefault();
        if (nuspec is null) yield break;

        var document = XDocument.Load(nuspec);
        var groups = document.Descendants().Where(element => element.Name.LocalName == "group"
            && element.Parent?.Name.LocalName == "dependencies").ToList();

        IEnumerable<XElement> dependencies;
        if (groups.Count == 0)
        {
            // Without groups, they are for every framework.
            dependencies = document.Descendants().Where(element => element.Name.LocalName == "dependency");
        }
        else
        {
            var byFramework = groups.ToDictionary(group => Normalize((string?)group.Attribute("targetFramework") ?? ""), group => group);
            // A group for no framework in particular is for all of them, when none is better.
            var best = TargetFramework.Best(byFramework.Keys, _targetFramework) ?? (byFramework.ContainsKey("") ? "" : null);
            if (best is null) yield break;
            dependencies = byFramework[best].Elements().Where(element => element.Name.LocalName == "dependency");
        }

        foreach (var dependency in dependencies)
        {
            var id = (string?)dependency.Attribute("id");
            if (string.IsNullOrWhiteSpace(id)) continue;

            // `exclude="Compile"`... (`all` is the whole package) is not about what the program needs at run time; only `all` is left out.
            if (string.Equals((string?)dependency.Attribute("exclude"), "all", StringComparison.OrdinalIgnoreCase)) continue;
            yield return (id, (string?)dependency.Attribute("version") ?? "0.0.0");
        }
    }

    /// <summary>`.NETStandard2.0` is `netstandard2.0`, `.NETCoreApp8.0` is `net8.0` (`netcoreapp3.1` below 5); the others are as they were written.</summary>
    internal static string Normalize(string framework)
    {
        if (framework.StartsWith(".NETStandard", StringComparison.OrdinalIgnoreCase)) return "netstandard" + framework[".NETStandard".Length..];

        if (framework.StartsWith(".NETCoreApp", StringComparison.OrdinalIgnoreCase))
        {
            var version = framework[".NETCoreApp".Length..];
            return Version.TryParse(version, out var parsed) && parsed.Major >= 5 ? "net" + version : "netcoreapp" + version;
        }

        return framework.ToLowerInvariant();
    }
}
