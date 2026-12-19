using System;
using System.Globalization;

namespace Tq.Std.Io;

internal static class NumberWriting
{
    /// <summary>A number formatted in a buffer of the stack and written from it: no string is made.</summary>
    public static void Write<T>(System.IO.TextWriter writer, T value) where T : ISpanFormattable
    {
        Span<char> buffer = stackalloc char[40];
        value.TryFormat(buffer, out var written, default, CultureInfo.InvariantCulture);
        writer.Write(buffer[..written]);
    }
}
