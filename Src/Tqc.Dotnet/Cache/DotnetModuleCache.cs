using System.Reflection;
using Mono.Cecil;
using Tqc.Dotnet.ProgramMembers;
using Tqc.Incremental;
using Tqc.IR.ProgramMembers;

namespace Tqc.Dotnet.Cache;

/// <summary>
/// The dotnet modules after the analysis, kept in <c>.tq-cache/inc/dotnet</c>. Reading the metadata of a big library and making
/// the graph of it is what takes the time; reading the graph back is a good deal faster.
/// </summary>
internal static class DotnetModuleCache
{
    /// <summary>The format of the files. Raised when the writer or the reader change what they put in or take from them.</summary>
    private const string FormatVersion = "dotnet-1";

    public const string Kind = "dotnet";

    /// <summary>
    /// The compiler that made a file is part of its version: the graph refers to the types of the IR and of the dotnet model,
    /// and a different build may mean different ones.
    /// </summary>
    private static readonly string Version = $"{FormatVersion}|{BuildId(typeof(DotnetModuleCache))}|{BuildId(typeof(IModule))}";

    private static string BuildId(Type type) => type.Assembly.ManifestModule.ModuleVersionId.ToString("N");

    public static IModule GetOrBuild(CacheDirectory cache, string moduleName, AssemblyDefinition[] assemblies,
        DefaultAssemblyResolver resolver, Func<DotnetModule> build)
    {
        var store = cache.Store(Kind);
        string key;
        try
        {
            key = CacheStore.KeyOf(moduleName, [Version, .. assemblies.Select(Describe)]);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return build();
        }

        var holder = ModuleDefinition.CreateModule("tq-cache", new ModuleParameters
        {
            Kind = ModuleKind.Dll,
            AssemblyResolver = resolver,
        });

        var cached = store.TryRead(key, Version, reader =>
            DotnetModuleReader.Read(reader, holder, _ => assemblies));
        if (cached is not null) return cached;

        var module = build();
        // Written to memory first: a module that cannot be written leaves no half file behind.
        try
        {
            using var buffer = new MemoryStream();
            using (var writer = new BinaryWriter(buffer, System.Text.Encoding.UTF8, leaveOpen: true))
                DotnetModuleWriter.Write(writer, module);

            store.TryWrite(key, Version, writer =>
            {
                writer.Flush();
                buffer.Position = 0;
                buffer.CopyTo(writer.BaseStream);
            });
        }
        catch (CacheNotSupportedException) { /* the module stays out of the cache */ }
        return module;
    }

    private static string Describe(AssemblyDefinition assembly)
        => $"{assembly.Name.Name}|{assembly.Name.Version}|{CacheStore.FingerprintOf(assembly.MainModule.FileName)}";
}
