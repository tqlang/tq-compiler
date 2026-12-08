namespace Tq.Std.Io;

[TqProtocol]
public interface TextWriter
{
    public void write(string text);
    public void writeLine(string text);

    // The numbers are written as they are, with no `string` made of them first (`i32` and `u32`, not the natural `int` and `uint`).
    public void write([TqType(TqTypeKind.I32)] int value);
    public void write([TqType(TqTypeKind.U32)] uint value);
    public void write(long value);
    public void write(ulong value);
}
