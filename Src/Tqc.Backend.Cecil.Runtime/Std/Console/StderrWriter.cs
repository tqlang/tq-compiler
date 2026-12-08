using Tq.Std.Io;

namespace Tq.Std.Console;

[TqStruct(typeof(Stream))]
public struct StderrWriter : TextWriter
{
    [TqFunction, TqOverride] public void write(string value) => System.Console.Error.Write(value);
    [TqFunction, TqOverride] public void writeLine(string value) => System.Console.Error.WriteLine(value);

    [TqFunction, TqOverride] public void write(int value) => NumberWriting.Write(System.Console.Error, value);
    [TqFunction, TqOverride] public void write(uint value) => NumberWriting.Write(System.Console.Error, value);
    [TqFunction, TqOverride] public void write(long value) => NumberWriting.Write(System.Console.Error, value);
    [TqFunction, TqOverride] public void write(ulong value) => NumberWriting.Write(System.Console.Error, value);
    
    [TqFunction, TqOverride] public void flush() => System.Console.Error.Flush();
    [TqFunction, TqOverride] public void close() => System.Console.Error.Close();
}
