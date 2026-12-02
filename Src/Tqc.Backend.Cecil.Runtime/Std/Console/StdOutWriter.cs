using Tq.Std.Io;

namespace Tq.Std.Console;

[TqStruct(typeof(Stream), typeof(TextWriter))]
public struct StdOutWriter
{
    [TqOverride] public void write(string value) => System.Console.Out.Write(value);
    [TqOverride] public void writeLine(string value) => System.Console.Out.WriteLine(value);
    
    [TqOverride] public void flush() => System.Console.Out.Flush();
}
