namespace Tq.Std.Io;

[TqProtocol]
public interface TextWriter
{
    public void write(string text);
    public void writeLine(string text);
}
