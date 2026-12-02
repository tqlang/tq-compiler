namespace Tq.Std.Io;

[TqProtocol, TqLinkage(Linkage.weak)]
public interface TextReader
{
    public string readLine();
    public string readAll();
}
