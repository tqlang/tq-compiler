using Tq.Builtin;
using TextWriter = Tq.Std.Io.TextWriter;

namespace Tq.Std.Fmt;

[TqProtocol]
public interface Formattable<in T>
{
    [TqFunction("format")]
    public void Format(Ref<TextWriter> writer, FormatSpec spec);
}
