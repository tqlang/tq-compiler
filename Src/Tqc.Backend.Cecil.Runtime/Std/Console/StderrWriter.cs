using Tq.Std.Io;

namespace Tq.Std.Console;

[TqStruct(typeof(Stream))]
public struct StderrWriter : TextWriter
{
    [TqFunction, TqOverride] public TextWriter write(string value)
    {
        System.Console.Error.Write(value);
        return this;
    }
    [TqFunction, TqOverride] public TextWriter writeLine(string value)
    {
        System.Console.Error.WriteLine(value);
        return this;
    }

    [TqFunction, TqOverride] public void write([TqType(TqTypeKind.I32)] int value) => NumberWriting.Write(System.Console.Error, value);
    [TqFunction, TqOverride] public void write([TqType(TqTypeKind.U32)] uint value) => NumberWriting.Write(System.Console.Error, value);
    [TqFunction, TqOverride] public void write(long value) => NumberWriting.Write(System.Console.Error, value);
    [TqFunction, TqOverride] public void write(ulong value) => NumberWriting.Write(System.Console.Error, value);
    
    [TqFunction, TqOverride] public void flush() => System.Console.Error.Flush();
    [TqFunction, TqOverride] public void close() => System.Console.Error.Close();
}
