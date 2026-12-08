using Tq.Std.Io;

namespace Tq.Std.Fs;

[TqStruct(typeof(Stream))]
public struct FileStream : TextWriter, TextReader, BinaryWriter
{
    [TqFunction, TqOverride] public void write(string value) { }
    [TqFunction, TqOverride] public void writeLine(string value) { }
    [TqFunction, TqOverride] public void write(int value) { }
    [TqFunction, TqOverride] public void write(uint value) { }
    [TqFunction, TqOverride] public void write(long value) { }
    [TqFunction, TqOverride] public void write(ulong value) { }
    [TqFunction, TqOverride] public string readLine() => "TODO";
    [TqFunction, TqOverride] public string readAll() => "TODO";
    
    [TqFunction, TqOverride] public void flush() { }
    [TqFunction, TqOverride] public void close() { }
}
