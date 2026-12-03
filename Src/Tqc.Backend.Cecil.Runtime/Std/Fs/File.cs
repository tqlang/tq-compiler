using Tq.Std.Io;

namespace Tq.Std.Fs;

[TqStruct(typeof(Stream))]
public readonly struct File(System.IO.FileStream stream)
{
    [TqFunction, TqOverride] public void flush() => stream.Flush();
    [TqFunction, TqOverride] public void close() => stream.Close();
}
