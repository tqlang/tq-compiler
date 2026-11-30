using System.Security.Cryptography;
using System.Text;

namespace Tqc.Incremental;

/// <summary>
/// A directory of files that can be thrown away: the compiler works without any of them. A file is read only if it is whole and
/// written by the same format and the same compiler (the <c>version</c>), and is written to a temporary file that replaces the
/// final one only when it is complete, so that a compiler and a language server using the same directory never see a half.
/// A file that cannot be read for any reason is a miss.
/// </summary>
public sealed class CacheStore(string directory)
{
    private static readonly byte[] Magic = "TQC\u0001"u8.ToArray();

    public string Directory => directory;

    /// <summary>The name of a file for what is in <paramref name="parts"/>: the same parts always give the same name.</summary>
    public static string KeyOf(string label, params string[] parts)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0', parts)));
        return $"{Sanitize(label)}.{Convert.ToHexString(hash, 0, 8).ToLowerInvariant()}";
    }

    /// <summary>The file, as the path, the size and the time of the last write: what tells that it is not the same file.</summary>
    public static string FingerprintOf(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? $"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}" : $"{info.FullName}|missing";
    }

    /// <summary>The value written under <paramref name="key"/>, or null if there is none, or it is not for <paramref name="version"/>.</summary>
    public T? TryRead<T>(string key, string version, Func<BinaryReader, T> read) where T : class
    {
        var path = PathOf(key);
        try
        {
            if (!File.Exists(path)) return null;

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
            using var reader = new BinaryReader(stream, Encoding.UTF8);

            if (!reader.ReadBytes(Magic.Length).AsSpan().SequenceEqual(Magic) || reader.ReadString() != version) return null;
            return read(reader);
        }
        catch (Exception exception) when (exception is IOException or EndOfStreamException or InvalidDataException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Writes a value. Returns whether it was: a cache that cannot be written (read-only folder, full disk) is no reason to stop.</summary>
    public bool TryWrite(string key, string version, Action<BinaryWriter> write)
    {
        var path = PathOf(key);
        var temporary = $"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            System.IO.Directory.CreateDirectory(directory);

            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(Magic);
                writer.Write(version);
                write(writer);
            }

            File.Move(temporary, path, overwrite: true);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            try { File.Delete(temporary); } catch (Exception) { /* nothing to do about it */ }
            return false;
        }
    }

    private string PathOf(string key) => Path.Combine(directory, key + ".tqc");

    private static string Sanitize(string label) =>
        string.Concat(label.Select(character => char.IsLetterOrDigit(character) || character is '-' or '_' or '.' ? character : '_'));
}
