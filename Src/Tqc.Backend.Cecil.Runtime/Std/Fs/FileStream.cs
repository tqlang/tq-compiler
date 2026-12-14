using Tq.Std.Io;

namespace Tq.Std.Fs;

[TqStruct(typeof(Stream))]
public struct FileStream : TextWriter, TextReader, BinaryWriter
{
    [TqFunction, TqOverride] public TextWriter write(string value) => this;
    [TqFunction, TqOverride] public TextWriter writeLine(string value) => this;
    [TqFunction, TqOverride] public void write([TqType(TqTypeKind.I32)] int value) { }
    [TqFunction, TqOverride] public void write([TqType(TqTypeKind.U32)] uint value) { }
    [TqFunction, TqOverride] public void write(long value) { }
    [TqFunction, TqOverride] public void write(ulong value) { }
    [TqFunction, TqOverride] public string readLine() => "TODO";
    [TqFunction, TqOverride] public string readAll() => "TODO";
    
    [TqFunction, TqOverride] public void flush() { }
    [TqFunction, TqOverride] public void close() { }
}
