using System.Text;
using Tq.Std.Fmt;

namespace Tq.Std.Io;

[TqProtocol]
public interface TextWriter
{
    [TqReturnsSelf] public void write(string text);
    [TqReturnsSelf] public void write(Rune c);
    [TqReturnsSelf] public void write(char c);
    
    [TqReturnsSelf] public void writeLine(string text);
    [TqReturnsSelf] public void writeLine(Rune c);
    [TqReturnsSelf] public void writeLine(char c);
    [TqReturnsSelf] public void writeLine();
    
    [TqReturnsSelf] public void format<T>(T value);
    [TqReturnsSelf] public void format<T>(T value, FormatSpec spec);
    
}
