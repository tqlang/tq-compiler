using Tq.Std.Io;

namespace Tq.Std.Console;

[TqStruct(typeof(Stream))]
public struct StdinReader : TextReader
{
    [TqFunction, TqOverride] public string readLine() => System.Console.In.ReadLine()!;
    [TqFunction, TqOverride] public string readAll() => System.Console.In.ReadToEnd();
    
    [TqFunction, TqOverride] public void flush() { }
    [TqFunction, TqOverride] public void close() => System.Console.In.Close();
}
