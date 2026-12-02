namespace Tq.Std.Io;

[TqProtocol, TqLinkage(Linkage.weak)]
public interface TextWriter
{
    public void write(string text);
    public void writeLine(string text);
}
