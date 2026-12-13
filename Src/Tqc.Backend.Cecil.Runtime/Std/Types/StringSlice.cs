using System;
using System.Numerics;
using System.Text;
using Tq.Builtin;

namespace Tq.Std.Types;

/// <summary>
/// A part of a string that is read without copying it (`Std.Types.StringSlice`): the string, where the part starts and how long it is, both in
/// UTF-16 units, which is how .NET stores it. Like `string`, it counts and indexes in codepoints (`char`): `text[2..5]` is one, and so is
/// the slice of a slice. <c>[]char</c> cannot be used for this, since a `char` has 4 bytes and the memory of a string has 2 for each unit.
/// </summary>
[TqStruct]
public readonly struct StringSlice
{
    private readonly string? _text;
    private readonly int _start;
    private readonly int _length;

    internal StringSlice(string? text, int start, int length)
    {
        _text = text;
        _start = start;
        _length = length;
    }

    /// <summary>The memory of the part, in UTF-16 units: what the .NET functions that take a `ReadOnlySpan&lt;char&gt;` receive.</summary>
    public ReadOnlySpan<char> Span => _text == null ? default : _text.AsSpan(_start, _length);

    /// <summary>The whole string as a slice: `StringSlice.of(text)`, which is also what takes a `string` where a slice is expected.</summary>
    [TqFunction]
    public static StringSlice of(string text) => new(text, 0, text.Length);

    /// <summary>The number of codepoints: `part.len`.</summary>
    [TqField]
    public int len
    {
        get
        {
            var count = 0;
            foreach (var _ in Span.EnumerateRunes()) count++;
            return count;
        }
    }

    /// <summary>The codepoint at the position (counted in codepoints): `part[index]`. A position out of the part is an error.</summary>
    [TqField]
    public Rune this[int index]
    {
        get
        {
            if (index < 0) throw new IndexOutOfRangeException($"The index {index} is out of the string");

            var position = 0;
            foreach (var rune in Span.EnumerateRunes())
            {
                if (position == index) return rune;
                position++;
            }

            throw new IndexOutOfRangeException($"The index {index} is out of the string (it has {position} characters)");
        }
    }

    /// <summary>`part[begin..end]`: the codepoints from `begin` up to, but without, `end` (<see cref="String.ToEnd"/> goes up to the last one). Still the same memory.</summary>
    [TqFunction, TqSliceOverload]
    public StringSlice slice(int begin, int end) => Part(_text, _start, _length, begin, end);

    /// <summary>`part[range]` where the range is a value, not written between the brackets.</summary>
    [TqFunction, TqSliceOverload]
    public StringSlice slice<TIndex>(Range<TIndex> range) where TIndex : IBinaryInteger<TIndex>, IMinMaxValue<TIndex>
    {
        if (range.Step != 1) throw new ArgumentException("A string is taken with a range without a step", nameof(range));
        return slice(int.CreateChecked(range.Start), range.HasEnd ? int.CreateChecked(range.End) : String.ToEnd);
    }

    /// <summary>The part as a `string`: the only place where the slice allocates, and not even there when the part is all of the string.</summary>
    [TqFunction]
    public string toOwnedString() => _text == null ? "" : _start == 0 && _length == _text.Length ? _text : new string(Span);

    /// <summary>What a string interpolation and `as string` give: the codepoints of the part.</summary>
    public override string ToString() => toOwnedString();

    /// <summary>`part == text`: the same codepoints.</summary>
    [TqFunction]
    public bool equals(string text) => Span.SequenceEqual(text);

    /// <summary>`part == other`: the same codepoints.</summary>
    [TqFunction]
    public bool equals(StringSlice other) => Span.SequenceEqual(other.Span);

    /// <summary>The order of two parts, by the codepoints (negative: this goes first).</summary>
    [TqFunction]
    public int compare(StringSlice other) => Span.SequenceCompareTo(other.Span);

    /// <summary>The order of the part and a string, by the codepoints (negative: the part goes first).</summary>
    [TqFunction]
    public int compare(string text) => Span.SequenceCompareTo(text);

    /// <summary>The part of the text between the two positions in codepoints, as a view of the same memory.</summary>
    internal static StringSlice Part(string? text, int start, int length, int begin, int end)
    {
        if (begin < 0) throw new ArgumentOutOfRangeException(nameof(begin), $"The part starts at {begin}, before the string");
        if (end != String.ToEnd && end < begin) throw new ArgumentOutOfRangeException(nameof(end), $"The part ends at {end}, before it starts at {begin}");

        var span = text == null ? default : text.AsSpan(start, length);
        var position = 0;
        var from = -1;
        var to = -1;
        var offset = 0;

        foreach (var rune in span.EnumerateRunes())
        {
            if (position == begin) from = offset;
            if (position == end) { to = offset; break; }

            offset += rune.Utf16SequenceLength;
            position++;
        }

        // The end is a place too: after the last codepoint.
        if (from < 0 && position == begin) from = offset;
        if (to < 0 && (end == String.ToEnd || position == end)) to = offset;

        if (from < 0) throw new ArgumentOutOfRangeException(nameof(begin), $"The part starts at {begin}, out of the string (it has {position} characters)");
        if (to < 0) throw new ArgumentOutOfRangeException(nameof(end), $"The part ends at {end}, out of the string (it has {position} characters)");

        return new StringSlice(text, start + from, to - from);
    }
}
