namespace Tq.Std.Io;

[TqProtocol]
public interface TextWriter
{
    public void write(string text);
    public void writeLine(string text);

    // The numbers are written as they are, with no `string` made of them first.
    public void write(int value);
    public void write(uint value);
    public void write(long value);
    public void write(ulong value);
}
