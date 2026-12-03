namespace Tq.Std.Fs;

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
