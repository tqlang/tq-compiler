using Tq.Builtin;
using TextWriter = Tq.Std.Io.TextWriter;

namespace Tq.Std.Fmt;

public interface Formattable<in T>
{
    [TqFunction("format")]
    public void Format(Ref<TextWriter> writer, T value, FormatSpec spec);
}
