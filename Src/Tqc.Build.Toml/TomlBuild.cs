using Tomlyn;
using Tomlyn.Model;
using Tqc.Build.Model;

namespace Tqc.Build.Toml;

public static class TomlBuild
{
    /// <summary>The file a folder is imported by: `import = ["./Model"]` reads `./Model/build.toml`.</summary>
    public const string ImportedFileName = "build.toml";

    public static BuildManifest Load(string manifestPath)
    {
        var manifestContent = File.ReadAllText(manifestPath);
        var document = TomlSerializer.Deserialize<TomlTable>(manifestContent)!;
        var manifest = ParseManifest(manifestPath, document);

        // What each module and each file that was read are, for the errors and for the files that are imported only once.
        var files = new HashSet<string>(StringComparer.Ordinal) { Path.GetFullPath(manifestPath) };
        var duplicated = manifest.Modules.GroupBy(module => module.Name).FirstOrDefault(group => group.Count() > 1);
        if (duplicated != null) throw new Exception($"The module '{duplicated.Key}' is declared more than once in '{manifestPath}'.");
        var origins = manifest.Modules.ToDictionary(module => module.Name, _ => Path.GetFullPath(manifestPath));

        if (document.TryGetValue("import", out var imports))
            Import(imports, Path.GetFullPath(manifestPath), manifest, files, origins);

        return manifest;
    }

    /// <summary>
    /// `import = ["./Model", "./Other/module.toml"]`: the modules (and the packages of nuget) of the files that the build file imports are
    /// part of the build as if they were declared in it. A folder is read by its `build.toml`. The paths are relative to the file that
    /// imports; only `[[module]]`, `nuget` and `import` count in an imported file (the project, the folders of output and of cache are
    /// the ones of the file that is built). A file that is imported twice, and a module declared twice, are errors.
    /// </summary>
    private static void Import(object value, string importer, BuildManifest manifest, HashSet<string> files, Dictionary<string, string> origins)
    {
        if (value is not TomlArray array || array.Any(item => item is not string))
            throw new Exception($"'import' must be an array of paths, in '{importer}'.");

        foreach (string entry in array)
        {
            var path = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(importer)!, ResourcePaths.Resolve(entry)));
            if (System.IO.Directory.Exists(path)) path = Path.Combine(path, ImportedFileName);
            if (!File.Exists(path))
                throw new Exception($"'{entry}', imported by '{importer}', is not a file ('{path}' was not found).");

            if (!files.Add(path))
                throw new Exception($"'{path}' is imported more than once (the last time by '{importer}').");

            var document = TomlSerializer.Deserialize<TomlTable>(File.ReadAllText(path))!;
            var imported = ParseManifest(path, document, ownFolder: Path.GetDirectoryName(path));

            foreach (var module in imported.Modules)
            {
                if (origins.TryGetValue(module.Name, out var other))
                    throw new Exception($"The module '{module.Name}' is declared in '{other}' and in '{path}'.");

                origins.Add(module.Name, path);
                manifest.Modules.Add(module);
            }

            foreach (var package in imported.NugetPackages)
            {
                var existing = manifest.NugetPackages.FirstOrDefault(known => string.Equals(known.Name, package.Name, StringComparison.OrdinalIgnoreCase));
                if (existing == null) manifest.NugetPackages.Add(package);
                else if (existing.Version != package.Version)
                    throw new Exception($"The nuget package '{package.Name}' is {existing.Version} in one file and {package.Version} in '{path}'.");
            }

            if (document.TryGetValue("import", out var inner)) Import(inner, path, manifest, files, origins);
        }
    }

    private static BuildManifest ParseManifest(string directory, TomlTable root, string? ownFolder = null)
    {
        var outDir = root.TryGetValue("out-dir", out var outValue) ? outValue?.ToString() ?? ".tq-out" : ".tq-out";
        var cacheDir = root.TryGetValue("cache-dir", out var cacheValue) ? cacheValue?.ToString() ?? ".tq-cache" : ".tq-cache";
        
        ProjectDefinition project = null!;
        if (root.TryGetValue("project", out var projectTableObj) && projectTableObj is TomlTable projectTable)
            project = ParseProject(projectTable);
        
        var manifest = new BuildManifest(directory) {
            OutDirectory   = outDir,
            CacheDirectory = cacheDir,
            Project        = project,
        };
        
        if (root.TryGetValue("module", out var moduleValue))
        {
            if (moduleValue is not TomlTableArray modules)
                throw new Exception("'module' must be an array of tables.");
            foreach (var value in modules) manifest.Modules.Add(ParseModule(value, ownFolder));
        }

        if (root.TryGetValue("nuget", out var nugetValue))
        {
            var packages = nugetValue switch
            {
                TomlTableArray tableArray => tableArray,
                TomlArray array when array.All(x => x is TomlTable) => array.Cast<TomlTable>(),
                _ => throw new Exception("'nuget' must be an array of tables."),
            };
            
            foreach (var table in packages)
            {
                var package = new NugetPackage(
                    GetRequiredString(table, "name"),
                    GetRequiredString(table, "version"),
                    GetOptionalString(table, "source")
                );

                if (manifest.NugetPackages.Any(existing => string.Equals(existing.Name, package.Name, StringComparison.OrdinalIgnoreCase)))
                    throw new Exception($"The nuget package '{package.Name}' is declared more than once.");

                manifest.NugetPackages.Add(package);
            }
        }
        return manifest;
    }

    private static ProjectDefinition ParseProject(TomlTable projectTable)
    {
        var name = projectTable["name"];
        var target = projectTable["target"];
        var root = projectTable["root"];
        
        return new ProjectDefinition
        {
            Name = name?.ToString()!,
            Target = target?.ToString()!,
            Root = root?.ToString()!,
        };
    }

    /// <param name="ownFolder">The folder of the file, for an imported one: the path of a module is relative to it (and not to the folder where the build is).</param>
    private static ModuleDefinition ParseModule(TomlTable table, string? ownFolder)
    {
        var module = new ModuleDefinition
        {
            Name = GetRequiredString(table, "name"),
            Type = GetOptionalString(table, "type"),
        };

        foreach (var (key, value) in table)
        {
            switch (key)
            {
                case "name":
                case "type":
                break;

                case "dependencies": ParseDependencies(value, module.Dependencies); break;

                // `res://` is the folder `Resources` published with the compiler.
                case "path" when value is string path:
                    var resolved = ResourcePaths.Resolve(path);
                    module.ExtraFields[key] = ownFolder != null && !Path.IsPathRooted(resolved) ? Path.GetFullPath(Path.Combine(ownFolder, resolved)) : resolved;
                    break;

                default: module.ExtraFields[key] = ConvertValue(value); break;
            }
        }
    
        return module;
    }
    
    private static void ParseDependencies(object value, List<ModuleDependency> output)
    {
        if (value is not TomlArray array) throw new Exception("'dependencies' must be an array.");
        foreach (var item in array)
        {
            if (item is not string text) throw new Exception("Module dependency must be a string.");
            output.Add(ParseDependency(text));
        }
    }
    private static ModuleDependency ParseDependency(string text)
    {
        var parts = text.Split(':', StringSplitOptions.TrimEntries);

        return parts switch
        {
            ["module", var name] => new ModuleReference(name),
            ["nuget", var name] => new NugetReference(name),

            ["dotnet", var name, var version]when Version.TryParse(version, out var parsedVersion) =>
                new DotnetAssemblyReference(name, parsedVersion),

            _ => throw new Exception($"Invalid module dependency '{text}'.")
        };
    }
    
    private static object? ConvertValue(object? value)
    {
        return value switch
        {
            null => null,

            string => value,
            bool   => value,

            int  => value,
            long => value,

            float  => value,
            double => value,

            TomlArray array => array.Select(ConvertValue).ToArray(),

            TomlTable table =>
                table.ToDictionary(
                    x => x.Key,
                    x => ConvertValue(x.Value)),

            _ => throw new Exception($"Unsupported TOML value: {value.GetType()}")
        };
    }
    private static string GetRequiredString(TomlTable table, string key)
    {
        if (!table.TryGetValue(key, out var value)) throw new Exception($"Missing required property '{key}'.");
        if (value is not string text) throw new Exception($"Property '{key}' must be a string.");
        return text;
    }
    private static string? GetOptionalString(TomlTable table, string key)
    {
        if (!table.TryGetValue(key, out var value)) return null;
        if (value is not string text) throw new Exception($"Property '{key}' must be a string.");
        return text;
    }
}
    