using System;
using Tq.Std.Io;

namespace Tq.Std;

/// <summary>`Std.Console`: the standard streams, and what is written to the standard output.</summary>
[TqNamespace("Console")]
public static class ConsoleStd
{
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

    [TqField("in")] public static StdinReader In => default;
    [TqField("out")] public static StdoutWriter Out => default;
    [TqField("err")] public static StderrWriter Err => default;

    [TqFunction("write")] public static void Write(int value) => System.Console.Out.Write(value);
    [TqFunction("write")] public static void Write(long value) => System.Console.Out.Write(value);
    [TqFunction("write")] public static void Write(ulong value) => System.Console.Out.Write(value);
    [TqFunction("write")] public static void Write(Int128 value) => System.Console.Out.Write(value);
    [TqFunction("write")] public static void Write(UInt128 value) => System.Console.Out.Write(value);
    [TqFunction("write")] public static void Write(string value) => System.Console.Out.Write(value);

    [TqFunction("writeln")] public static void WriteLine(int value) => System.Console.Out.WriteLine(value);
    [TqFunction("writeln")] public static void WriteLine(long value) => System.Console.Out.WriteLine(value);
    [TqFunction("writeln")] public static void WriteLine(ulong value) => System.Console.Out.WriteLine(value);
    [TqFunction("writeln")] public static void WriteLine(Int128 value) => System.Console.Out.WriteLine(value);
    [TqFunction("writeln")] public static void WriteLine(UInt128 value) => System.Console.Out.WriteLine(value);
    [TqFunction("writeln")] public static void WriteLine(string value) => System.Console.Out.WriteLine(value);
    [TqFunction("writeln")] public static void WriteLine() => System.Console.Out.WriteLine();
}
