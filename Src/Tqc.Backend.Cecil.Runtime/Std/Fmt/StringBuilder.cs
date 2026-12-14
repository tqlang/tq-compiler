using Tq.Std.Io;

namespace Tq.Std.Fmt;

[TqStruct]
public struct StringBuilder() : TextWriter
{
    private readonly System.Text.StringBuilder _sb = new();
    
    [TqFunction, TqOverride] public TextWriter write(string text)
    {
        _sb.Append(text);
        return this;
    }
    [TqFunction, TqOverride] public TextWriter writeLine(string text)
    {
        _sb.AppendLine(text);
        return this;
    }

    [TqFunction, TqOverride] public void write([TqType(TqTypeKind.I32)] int value) => _sb.Append(value);
    [TqFunction, TqOverride] public void write([TqType(TqTypeKind.U32)] uint value) => _sb.Append(value);
    [TqFunction, TqOverride] public void write(long value) => _sb.Append(value);
    [TqFunction, TqOverride] public void write(ulong value) => _sb.Append(value);
    
    [TqFunction] public string toOwnedString() {
        var str = _sb.ToString();
        _sb.Clear();
        return str;
    }
}
