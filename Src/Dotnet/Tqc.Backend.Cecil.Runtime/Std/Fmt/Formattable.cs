using Tq.Builtin;
using TextWriter = Tq.Std.Io.TextWriter;

namespace Tq.Std.Fmt;

[TqProtocol]
public interface Formattable
{
    public void format(Ref<TextWriter> writer, FormatSpec spec);
}
