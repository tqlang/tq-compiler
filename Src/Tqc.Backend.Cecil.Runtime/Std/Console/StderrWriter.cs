using Tq.Std.Io;

namespace Tq.Std.Console;

[TqStruct(typeof(Stream))]
public struct StderrWriter : TextWriter
{
    [TqOverride] public TextWriter write(string value)
    {
        System.Console.Error.Write(value);
        return this;
    }
    [TqOverride] public TextWriter writeLine(string value)
    {
        System.Console.Error.WriteLine(value);
        return this;
    }
    
    [TqOverride] public void flush() => System.Console.Error.Flush();
    [TqOverride] public void close() => System.Console.Error.Close();
}
