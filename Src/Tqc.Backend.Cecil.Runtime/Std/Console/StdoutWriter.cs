using System;
using System.Text;
using Tq.Builtin;
using Tq.Std.Fmt;
using Tq.Std.Io;

namespace Tq.Std.Console;

[TqStruct(typeof(Stream))]
public struct StdoutWriter : TextWriter
{
    [TqOverride] public void write(string value) => System.Console.Out.Write(value);
    [TqOverride] public void write(Rune c)
    {
        Span<char> buffer = stackalloc char[2];
        var length = c.EncodeToUtf16(buffer);
        System.Console.Out.Write(buffer[..length]);
    }
    [TqOverride] public void write(char c) => System.Console.Out.Write(c);
    
    [TqOverride] public void writeLine(string value) => System.Console.Out.WriteLine(value);
    [TqOverride] public void writeLine(Rune c)
    {
        Span<char> buffer = stackalloc char[2];
        var length = c.EncodeToUtf16(buffer);
        System.Console.Out.WriteLine(buffer[..length]);
    }
    [TqOverride] public void writeLine(char c) => System.Console.Out.WriteLine(c);
    [TqOverride] public void writeLine() => System.Console.Out.WriteLine();
    
    [TqOverride] public void format<T>(T value) => format(value, default);
    [TqOverride] public void format<T>(T value, FormatSpec spec)
    {
        switch (value)
        {
            case Formattable f: f.format(((TextWriter)this).AsRef(), spec); break;
            case IFormattable f: System.Console.Out.Write(f.ToString(spec.presentation!, null) ?? ""); break;
            default: System.Console.Out.Write(value?.ToString() ?? ""); break;
        }
    }


    [TqOverride] public void flush() => System.Console.Out.Flush();
    [TqOverride] public void close() => System.Console.Out.Close();
}
