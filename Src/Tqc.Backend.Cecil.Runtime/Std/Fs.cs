using Tq.Std.Io;

namespace Tq.Std;

/// <summary>`Std.Fs`: files and directories.</summary>
[TqNamespace("Fs")]
public static class FsStd
{
    [TqTypedef]
    public enum SeekOrigin
    {
        begin = System.IO.SeekOrigin.Begin,
        current = System.IO.SeekOrigin.Current,
        end = System.IO.SeekOrigin.End,
    }

    [TqTypedef]
    public enum FileMode
    {
        createNew = System.IO.FileMode.CreateNew,
        create = System.IO.FileMode.Create,
        open = System.IO.FileMode.Open,
        openOrCreate = System.IO.FileMode.OpenOrCreate,
        truncate = System.IO.FileMode.Truncate,
        append = System.IO.FileMode.Append,
    }

    [TqTypedef]
    public enum FileAccess
    {
        RO = System.IO.FileAccess.Read,
        WO = System.IO.FileAccess.Write,
        RW = System.IO.FileAccess.ReadWrite,
    }

    /// <summary>An open file.</summary>
    [TqStruct]
    public readonly struct File(System.IO.FileStream stream)
    {
        private readonly System.IO.FileStream _stream = stream;

        internal void Close() => _stream.Close();
    }

    [TqStruct]
    public readonly struct FileInfo
    {
        [TqField("name")] public readonly string Name;
        [TqField("directory")] public readonly string Directory;
        [TqField("length")] public readonly nuint Length;

        internal FileInfo(System.IO.FileInfo info)
        {
            Name = info.Name;
            Directory = info.DirectoryName ?? "";
            Length = (nuint)info.Length;
        }
    }

    /// <summary>A stream of a file. Not done yet: it does nothing.</summary>
    [TqStruct(typeof(Stream), typeof(TextWriter), typeof(TextReader), typeof(BinaryWriter))]
    public struct FileStream
    {
        [TqOverride] public void write(string value) { }
        [TqOverride] public void writeLine(string value) { }
        [TqOverride] public string readLine() => "TODO";
        [TqOverride] public string readAll() => "TODO";
        [TqOverride] public void flush() { }
    }

    [TqFunction("open")]
    public static File Open(string path) =>
        new(new System.IO.FileStream(path, System.IO.FileMode.OpenOrCreate, System.IO.FileAccess.Read));

    [TqFunction("fileExists")] public static bool FileExists(string path) => System.IO.File.Exists(path);
    [TqFunction("readAllText")] public static string ReadAllText(string path) => System.IO.File.ReadAllText(path);
    [TqFunction("writeAllText")] public static void WriteAllText(string path, string content) => System.IO.File.WriteAllText(path, content);

    /// <summary>`Std.Fs.Path`.</summary>
    [TqNamespace("Path")]
    public static class PathStd
    {
        [TqFunction("getRootedPath")] public static string GetRootedPath(string relative) => System.IO.Path.GetFullPath(relative);
        [TqFunction("getDirectoryName")] public static string GetDirectoryName(string path) => System.IO.Path.GetDirectoryName(path)!;

        [TqFunction("getFileName")]
        public static string GetFileName(string path, bool includesExtension) =>
            includesExtension ? System.IO.Path.GetFileName(path) : System.IO.Path.GetFileNameWithoutExtension(path);

        [TqFunction("combine")] public static string Combine(string[] parts) => System.IO.Path.Combine(parts);
        [TqFunction("setCwd")] public static void SetCwd(string path) => System.IO.Directory.SetCurrentDirectory(path);
    }
}
