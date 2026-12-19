namespace Tq.Std.Fs;

[TqStruct]
public readonly struct FileInfo
{
    [TqField] public readonly string name;
    [TqField] public readonly string directory;
    [TqField] public readonly nuint length;

    internal FileInfo(System.IO.FileInfo info)
    {
        name      = info.Name;
        directory = info.DirectoryName ?? "";
        length    = (nuint)info.Length;
    }
}
