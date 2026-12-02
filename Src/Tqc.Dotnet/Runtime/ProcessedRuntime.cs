using System.Text;
using Tqc.Incremental;

namespace Tqc.Dotnet.Runtime;

/// <summary>
/// `Tq.Runtime.dll` after the preprocessor (<see cref="RuntimeProcessor"/>) and what the preprocessor learned of it. The result is
/// kept in <c>.tq-cache/inc/runtime</c>: it only changes if the file of the runtime does, or the compiler does.
/// </summary>
public sealed class ProcessedRuntime(byte[] assembly, RuntimeManifest manifest)
{
    public const string FileName = "Tq.Runtime.dll";
    public const string Kind = "runtime";
    private const string FormatVersion = "runtime-1";

    private static readonly string Version = $"{FormatVersion}|{typeof(RuntimeProcessor).Assembly.ManifestModule.ModuleVersionId:N}";

    /// <summary>The bytes of the processed assembly: the one the build reads, and writes to its output.</summary>
    public byte[] Assembly => assembly;
    public RuntimeManifest Manifest => manifest;

    /// <summary>The runtime next to the compiler; read from the cache if it is there and is of this file, made (and kept) if not.</summary>
    public static ProcessedRuntime Load(CacheDirectory? cache)
    {
        var path = Path.Combine(AppContext.BaseDirectory, FileName);
        if (!File.Exists(path)) throw new RuntimeProcessingException($"'{FileName}' was not found next to the compiler (expected at '{path}')");

        var store = cache?.Store(Kind);
        var key = CacheStore.KeyOf("tq-runtime", Version, CacheStore.FingerprintOf(path));

        var cached = store?.TryRead(key, Version, reader =>
        {
            var json = reader.ReadString();
            var bytes = reader.ReadBytes(reader.ReadInt32());
            return new ProcessedRuntime(bytes, RuntimeManifest.FromJson(json));
        });
        if (cached is not null) return cached;

        var (processed, manifest) = RuntimeProcessor.Process(path);
        store?.TryWrite(key, Version, writer =>
        {
            writer.Write(manifest.ToJson());
            writer.Write(processed.Length);
            writer.Write(processed);
        });
        return new ProcessedRuntime(processed, manifest);
    }
}
