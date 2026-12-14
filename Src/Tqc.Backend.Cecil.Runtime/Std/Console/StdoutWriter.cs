using Tq.Std.Io;

namespace Tq.Std.Console;

[TqStruct(typeof(Stream))]
public struct StdoutWriter : TextWriter
{
    [TqFunction, TqOverride] public TextWriter write(string value)
    {
        System.Console.Out.Write(value);
        return this;
    }
    [TqFunction, TqOverride] public TextWriter writeLine(string value)
    {
        System.Console.Out.WriteLine(value);
        return this;
    }
    
    [TqFunction, TqOverride] public void flush() => System.Console.Out.Flush();
    [TqFunction, TqOverride] public void close() => System.Console.Out.Close();
}
