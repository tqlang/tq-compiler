// The instances, the properties and the functions of the console are in Tq now (Resources/Lib/Std/Console/console.tq).
// The reader and the writers (StdinReader, StdoutWriter, StderrWriter) stay here.

// using System;
//
// namespace Tq.Std.Console;
//
// // This is a temporary fix, those members should be implemented in TQ
//
// [TqNamespace]
// public static class ConsoleFunctions
// {
//     [TqField("in")] public static StdinReader In => default;
//     [TqField("out")] public static StdoutWriter Out => default;
//     [TqField("err")] public static StderrWriter Err => default;
//
//     [TqFunction("write")] public static void Write(int value) => System.Console.Out.Write(value);
//     [TqFunction("write")] public static void Write(long value) => System.Console.Out.Write(value);
//     [TqFunction("write")] public static void Write(ulong value) => System.Console.Out.Write(value);
//     [TqFunction("write")] public static void Write(Int128 value) => System.Console.Out.Write(value);
//     [TqFunction("write")] public static void Write(UInt128 value) => System.Console.Out.Write(value);
//     [TqFunction("write")] public static void Write(string value) => System.Console.Out.Write(value);
//
//     [TqFunction("writeln")] public static void WriteLine(int value) => System.Console.Out.WriteLine(value);
//     [TqFunction("writeln")] public static void WriteLine(long value) => System.Console.Out.WriteLine(value);
//     [TqFunction("writeln")] public static void WriteLine(ulong value) => System.Console.Out.WriteLine(value);
//     [TqFunction("writeln")] public static void WriteLine(Int128 value) => System.Console.Out.WriteLine(value);
//     [TqFunction("writeln")] public static void WriteLine(UInt128 value) => System.Console.Out.WriteLine(value);
//     [TqFunction("writeln")] public static void WriteLine(string value) => System.Console.Out.WriteLine(value);
//     [TqFunction("writeln")] public static void WriteLine() => System.Console.Out.WriteLine();
// }
