using Tq.Std.Io;

namespace Tq.Std.Fmt;

[TqStruct]
public struct StringBuilder() : TextWriter
{
    private readonly System.Text.StringBuilder _sb = new();
    
    [TqFunction, TqOverride] public void write(string text) => _sb.Append(text);
    [TqFunction, TqOverride] public void writeLine(string text) => _sb.AppendLine(text);

    [TqFunction, TqOverride] public void write(int value) => _sb.Append(value);
    [TqFunction, TqOverride] public void write(uint value) => _sb.Append(value);
    [TqFunction, TqOverride] public void write(long value) => _sb.Append(value);
    [TqFunction, TqOverride] public void write(ulong value) => _sb.Append(value);
    
    [TqFunction] public string toOwnedString() {
        var str = _sb.ToString();
        _sb.Clear();
        return str;
    }
}
