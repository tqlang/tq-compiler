namespace Tq.Std.Fs;

[TqNamespace("Path")]
public static class PathStd
{
    [TqFunction] public static string getRootedPath(string relative) => System.IO.Path.GetFullPath(relative);
    [TqFunction] public static string getDirectoryName(string path) => System.IO.Path.GetDirectoryName(path)!;

    [TqFunction] public static string getFileName(string path, bool includesExtension) => includesExtension
        ? System.IO.Path.GetFileName(path)
        : System.IO.Path.GetFileNameWithoutExtension(path);

    [TqFunction] public static string combine(string[] parts) => System.IO.Path.Combine(parts);
    [TqFunction] public static void setCwd(string path) => System.IO.Directory.SetCurrentDirectory(path);
}