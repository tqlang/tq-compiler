namespace Tq.Std.Io;

[TqAbstract, TqStruct, TqLinkage(Linkage.weak)]
public struct Stream
{
    [TqVirtual]
    public void flush() => throw new NoBodyException();
    
    
}
