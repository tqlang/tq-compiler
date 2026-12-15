using System.Text;

namespace Tq.Std.Fs;

public readonly struct File(System.IO.FileStream _stream)
{
    [TqField] public FileStream stream => new(_stream, new UTF8Encoding());
}
