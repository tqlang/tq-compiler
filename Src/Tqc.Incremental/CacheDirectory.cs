namespace Tqc.Incremental;

/// <summary>
/// The `.tq-cache` of a project, next to its build file (where `.tq-out` is). What the compiler keeps to not do again lives in
/// `inc`; what is only to be looked at (the IR as text) in `debug`. The compiler and the language server read and write it.
/// </summary>
public sealed class CacheDirectory(string root)
{
    public const string Name = ".tq-cache";

    /// <summary>The cache of the project whose build file is at <paramref name="buildFile"/>.</summary>
    public static CacheDirectory Of(string buildFile) =>
        new(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(buildFile))!, Name));

    public string Root => root;

    /// <summary>What the next compilation can reuse.</summary>
    public string Incremental => Path.Combine(root, "inc");

    /// <summary>Dumps for who is debugging the compiler or the code (the IR, with `--dump-ir`).</summary>
    public string Debug => Path.Combine(root, "debug");

    /// <summary>A store inside `inc`, for one kind of thing (`dotnet`, for the metadata of the .NET modules).</summary>
    public CacheStore Store(string kind) => new(Path.Combine(Incremental, kind));
}
