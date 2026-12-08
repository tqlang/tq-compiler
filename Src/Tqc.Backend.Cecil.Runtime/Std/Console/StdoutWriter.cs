using Tq.Std.Io;

namespace Tq.Std.Console;

[TqStruct(typeof(Stream))]
public struct StdoutWriter : TextWriter
{
    [TqFunction, TqOverride] public void write(string value) => System.Console.Out.Write(value);
    [TqFunction, TqOverride] public void writeLine(string value) => System.Console.Out.WriteLine(value);

    [TqFunction, TqOverride] public void write([TqType(TqTypeKind.I32)] int value) => NumberWriting.Write(System.Console.Out, value);
    [TqFunction, TqOverride] public void write([TqType(TqTypeKind.U32)] uint value) => NumberWriting.Write(System.Console.Out, value);
    [TqFunction, TqOverride] public void write(long value) => NumberWriting.Write(System.Console.Out, value);
    [TqFunction, TqOverride] public void write(ulong value) => NumberWriting.Write(System.Console.Out, value);
    
    [TqFunction, TqOverride] public void flush() => System.Console.Out.Flush();
    [TqFunction, TqOverride] public void close() => System.Console.Out.Close();
}
