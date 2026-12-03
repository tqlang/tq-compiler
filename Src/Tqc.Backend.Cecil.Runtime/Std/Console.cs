using System;

namespace Tq.Std.Console;

/// <summary>`Std.Console`: the standard streams, and what is written to the standard output.</summary>
[TqNamespace]
public static class ConsoleFunctions
{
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
