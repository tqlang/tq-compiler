using Tq.Std.Io;

namespace Tq.Std.Console;

[TqStruct(typeof(Stream), typeof(TextReader))]
public struct StdInReader
{
    [TqOverride] public string readLine() => System.Console.In.ReadLine()!;
    [TqOverride] public string readAll() => System.Console.In.ReadToEnd();
    
    [TqOverride] public void flush() {}
}
