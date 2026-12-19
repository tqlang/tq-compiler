
namespace Tq.Std.Fs;

[TqNamespace]
public static class FsFunctions
{
    [TqFunction] public static File open(string path) => new(new System.IO.FileStream(path, System.IO.FileMode.OpenOrCreate, System.IO.FileAccess.Read));

    [TqFunction] public static bool fileExists(string path) => System.IO.File.Exists(path);
    [TqFunction] public static string readAllText(string path) => System.IO.File.ReadAllText(path);
    [TqFunction] public static void writeAllText(string path, string content) => System.IO.File.WriteAllText(path, content);
}
