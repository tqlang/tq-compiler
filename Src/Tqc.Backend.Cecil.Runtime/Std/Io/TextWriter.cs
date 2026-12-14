namespace Tq.Std.Io;

[TqProtocol]
public interface TextWriter
{
    [TqReturnsSelf] public TextWriter write(string text);
    [TqReturnsSelf] public TextWriter writeLine(string text);
    
}
