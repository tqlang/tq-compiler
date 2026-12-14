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

    [TqFunction] public TextWriter write(string text)
    {
        if (!string.IsNullOrEmpty(text)) Append(text.AsSpan());
        return this;
    }
    [TqFunction] public TextWriter writeLine(string text)
    {
        if (!string.IsNullOrEmpty(text)) Append(text.AsSpan());
        Append(Environment.NewLine.AsSpan());
        return this;
    }

    [TqFunction] public TextWriter writeLine()
    {
        Append(Environment.NewLine.AsSpan());
        return this;
    }

    public TextWriter writeRepeat(char c, int times)
    {
        if (times <= 0) return this;

        EnsureCapacity(times);
        _slice.Part(_pos, times).Span.Fill(c);
        _pos += times;

        return this;
    }
    [TqFunction] public TextWriter writeRepeat(Rune c, int times) => writeRepeat(c.ToString(), times);
    [TqFunction] public TextWriter writeRepeat(string s, int times)
    {
        if (string.IsNullOrEmpty(s) || times <= 0) return this;

        var span = s.AsSpan();
        EnsureCapacity(span.Length * times);
        for (var i = 0; i < times; i++)
        {
            span.CopyTo(_slice.Part(_pos).Span);
            _pos += span.Length;
        }

        return this;
    }

    public void Append(ReadOnlySpan<char> value)
    {
        if (value.IsEmpty) return;

        EnsureCapacity(value.Length);
        value.CopyTo(_slice.Part(_pos));
        _pos += value.Length;
    }

    [TqFunction] public string toOwnedString()
    {
        var result = _pos == 0 ? string.Empty : new string(_slice.Part(0, _pos));
        Dispose();
        return result;
    }

    public void Dispose()
    {
        _pos = 0;
        _slice = default;
        var rented = _rentedArray;
        _rentedArray = null;
        if (rented is not null) ArrayPool<char>.Shared.Return(rented);
    }

    private void EnsureCapacity(int additionalChars)
    {
        var required = _pos + additionalChars;
        if (_slice.Length >= required) return;

        var newSize = Math.Max(required, Math.Max(256, _slice.Length * 2));
        var nextArray = ArrayPool<char>.Shared.Rent(newSize);

        if (_pos > 0) _slice.Part(0, _pos).CopyTo(nextArray);

        var oldArray = _rentedArray;
        _rentedArray = nextArray;
        _slice       = nextArray;

        if (oldArray is not null) ArrayPool<char>.Shared.Return(oldArray);
    }
}
