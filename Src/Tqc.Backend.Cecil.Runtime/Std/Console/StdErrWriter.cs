using Tq.Std.Io;

namespace Tq.Std.Console;

[TqStruct(typeof(Stream), typeof(TextWriter))]
public struct StdErrWriter
{
    [TqOverride] public void write(string value) => System.Console.Error.Write(value);
    [TqOverride] public void writeLine(string value) => System.Console.Error.WriteLine(value);
    
    [TqOverride] public void flush() => System.Console.Error.Flush();
}
