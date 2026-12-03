using System;
using Tq.Std.Io;

namespace Tq.Std.Console;

[TqStruct(typeof(Stream), typeof(TextWriter))]
public struct StdoutWriter
{
    [TqOverride] public void write(string value) => System.Console.Out.Write(value);
    [TqOverride] public void writeLine(string value) => System.Console.Out.WriteLine(value);
    [TqOverride] public void flush() => System.Console.Out.Flush();
}

[TqStruct(typeof(Stream), typeof(TextWriter))]
public struct StderrWriter
{
    [TqOverride] public void write(string value) => System.Console.Error.Write(value);
    [TqOverride] public void writeLine(string value) => System.Console.Error.WriteLine(value);
    [TqOverride] public void flush() => System.Console.Error.Flush();
}

[TqStruct(typeof(Stream), typeof(TextReader))]
public struct StdinReader
{
    [TqOverride] public string readLine() => System.Console.In.ReadLine()!;
    [TqOverride] public string readAll() => System.Console.In.ReadToEnd();
    [TqOverride] public void flush() { }
}
