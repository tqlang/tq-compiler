using Tq.Std.Io;

namespace Tq.Std.Fmt;

[TqStruct]
public struct StringBuilder() : TextWriter
{
    private readonly System.Text.StringBuilder _sb = new();
    
    [TqOverride] public void write(string text) => _sb.Append(text);
    [TqOverride] public void writeLine(string text) => _sb.AppendLine(text);
    
    public string toOwnedString() {
        var str = _sb.ToString();
        _sb.Clear();
        return str;
    }
}
