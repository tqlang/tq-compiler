
namespace Tq.Std.Fs;

/// <summary>`Std.Fs`: files and directories.</summary>
[TqNamespace]
public static class FsFunctions
{
    [TqFunction("open")]
    public static File Open(string path) =>
        new(new System.IO.FileStream(path, System.IO.FileMode.OpenOrCreate, System.IO.FileAccess.Read));

    [TqFunction("fileExists")] public static bool FileExists(string path) => System.IO.File.Exists(path);
    [TqFunction("readAllText")] public static string ReadAllText(string path) => System.IO.File.ReadAllText(path);
    [TqFunction("writeAllText")] public static void WriteAllText(string path, string content) => System.IO.File.WriteAllText(path, content);
}
