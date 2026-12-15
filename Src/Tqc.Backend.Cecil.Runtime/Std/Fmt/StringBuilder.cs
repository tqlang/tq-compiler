using System;
using System.Buffers;
using System.Text;
using Tq.Builtin;
using Tq.Std.Io;

namespace Tq.Std.Fmt;

[TqStruct]
public struct StringBuilder : TextWriter, IDisposable
{
    private char[]? _rentedArray;
    private Slice<char> _slice;
    private int _pos;

    public StringBuilder() : this(256) { }

    public StringBuilder(int initialCapacity)
    {
        var capacity = Math.Max(64, initialCapacity);
        _rentedArray = ArrayPool<char>.Shared.Rent(capacity);
        _slice = _rentedArray;
        _pos = 0;
    }
    public StringBuilder(Slice<char> stackBuffer)
    {
        _rentedArray = null;
        _slice       = stackBuffer;
        _pos         = 0;
    }

    public override string ToString() => _pos == 0 ? string.Empty : new string(_slice.Part(0, _pos));
    
    #region TextWriter
    
    [TqOverride] public void write(string text)
    {
        if (!string.IsNullOrEmpty(text)) Append(text.AsSpan());
    }
    [TqOverride] public void write(char c)
    {
        EnsureCapacity(1);
        _slice.Part(_pos, 1).Span[0] = c;
        _pos++;
    }
    [TqOverride] public void write(Rune c)
    {
        EnsureCapacity(2);
        var written = c.EncodeToUtf16(_slice.Part(_pos).Span);
        _pos += written;
    }
    
    [TqOverride] public void writeLine(string text)
    {
        if (!string.IsNullOrEmpty(text)) Append(text.AsSpan());
        Append(Environment.NewLine.AsSpan());
    }
    [TqOverride] public void writeLine(char c)
    {
        write(c);
        Append(Environment.NewLine.AsSpan());
    }
    [TqOverride] public void writeLine(Rune c)
    {
        write(c);
        Append(Environment.NewLine.AsSpan());
    }
    [TqOverride] public void writeLine() => Append(Environment.NewLine.AsSpan());
    
    [TqOverride] public void format<T>(T value) => format(value, default);
    [TqOverride] public void format<T>(T value, FormatSpec spec)
    {
        switch (value)
        {
            case Formattable f:
            {
                // `((TextWriter)this)` is a boxed COPY of this struct: what the formattable writes there advances the position of the copy, and
                // the original never sees it. So it writes into a builder of its own, boxed once, and that is appended.
                TextWriter inner = new StringBuilder();
                f.format(inner.AsRef(), spec);
                Append(((StringBuilder)inner).toOwnedString().AsSpan());
                break;
            }
            case IFormattable f: Append(f.ToString(spec.presentation!, null) ?? ""); break;
            default: Append(value?.ToString() ?? ""); break;
        }
    }

    #endregion
    
    [TqFunction, TqReturnsSelf] public void writeRepeat(char c, int times)
    {
        if (times <= 0) return;

        EnsureCapacity(times);
        _slice.Part(_pos, times).Span.Fill(c);
        _pos += times;
    }
    [TqFunction, TqReturnsSelf] public void writeRepeat(Rune c, int times)
    {
        if (times <= 0) return;

        Span<char> temp = stackalloc char[2];
        var written = c.EncodeToUtf16(temp);

        var total = checked(written * times);
        EnsureCapacity(total);

        var destination = _slice.Part(_pos, total).Span;
        for (var i = 0; i < times; i++) temp[..written].CopyTo(destination[(i * written)..]);

        _pos += total;
    }
    [TqFunction, TqReturnsSelf] public void writeRepeat(string s, int times)
    {
        if (string.IsNullOrEmpty(s) || times <= 0) return;

        var span = s.AsSpan();
        EnsureCapacity(checked(span.Length * times));
        for (var i = 0; i < times; i++)
        {
            span.CopyTo(_slice.Part(_pos).Span);
            _pos += span.Length;
        }
    }

    [TqFunction] public string toOwnedString()
    {
        var result = _pos == 0 ? string.Empty : new string(_slice.Part(0, _pos));
        Dispose();
        return result;
    }
    
    public void Append(ReadOnlySpan<char> value)
    {
        if (value.IsEmpty) return;

        EnsureCapacity(value.Length);
        value.CopyTo(_slice.Part(_pos));
        _pos += value.Length;
    }
    
    private void EnsureCapacity(int additionalChars)
    {
        var required = checked(_pos + additionalChars);
        if (_slice.Length >= required) return;

        if (required > Array.MaxLength) throw new OutOfMemoryException();
        var newSize = (int)Math.Min(Array.MaxLength, Math.Max(required, Math.Max(256L, _slice.Length * 2L)));
        var nextArray = ArrayPool<char>.Shared.Rent(newSize);

        if (_pos > 0) _slice.Part(0, _pos).CopyTo(nextArray);

        var oldArray = _rentedArray;
        _rentedArray = nextArray;
        _slice       = nextArray;

        if (oldArray is not null) ArrayPool<char>.Shared.Return(oldArray);
    }
    
    public void Dispose()
    {
        _pos = 0;
        _slice = default;
        var rented = _rentedArray;
        _rentedArray = null;
        if (rented is not null) ArrayPool<char>.Shared.Return(rented);
    }
}
