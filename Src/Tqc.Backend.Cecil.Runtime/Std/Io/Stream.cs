namespace Tq.Std.Io;

[TqAbstract, TqStruct]
public struct Stream
{
    [TqVirtual]
    public void flush() => throw new NoBodyException();
    
    
}
