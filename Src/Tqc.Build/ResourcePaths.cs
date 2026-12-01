namespace Tqc.Build;

/// <summary>
/// The `Resources` folder that is published with the compiler (the standard library and the like), as `res://` in the build file.
/// `res://Lib/Std` is the folder `Lib/Std` inside it.
/// </summary>
public static class ResourcePaths
{
    public const string Scheme = "res://";

    /// <summary>The folder `Resources` next to the executable of the compiler.</summary>
    public static string Directory => Path.Combine(AppContext.BaseDirectory, "Resources");

    public static bool IsResource(string path) => path.StartsWith(Scheme, StringComparison.Ordinal);

    /// <summary>Replaces the `res://` at the start of the path by the full path of the folder `Resources`; any other path stays as it is.</summary>
    public static string Resolve(string path) =>
        IsResource(path) ? Path.Combine(Directory, path[Scheme.Length..].TrimStart('/', '\\')) : path;
}
