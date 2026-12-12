using System;
using System.Numerics;
using System.Text;
using Tq.Builtin;

namespace Tq.Std.Types;

/// <summary>
/// What a string is to Tq: a sequence of Unicode codepoints (<c>char</c>), not of the UTF-16 units .NET stores it in. The string itself is a
/// `System.String`; this class gives the operations that Tq has on it (`s.len`, `s[i]`, `s[begin..end]`), all counted in codepoints.
/// It is where `Std.Types.String` is, and the compiler finds it by its role.
/// </summary>
[TqRole(TqRoleKind.Strings)]
public static class String
{
    /// <summary>The `end` of a slice with no end (`text[2..*]`): up to the last codepoint.</summary>
    public const int ToEnd = int.MaxValue;

    /// <summary>The number of codepoints of the string (`s.len`).</summary>
    public static int RuneCount(string text)
    {
        var count = 0;
        foreach (var _ in text.EnumerateRunes()) count++;
        return count;
    }

    /// <summary>The codepoint at the position (counted in codepoints). A position out of the string is an error.</summary>
    public static Rune RuneAt(string text, int index)
    {
        if (index < 0) throw new IndexOutOfRangeException($"The index {index} is out of the string");

        var position = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (position == index) return rune;
            position++;
        }

        throw new IndexOutOfRangeException($"The index {index} is out of the string (it has {position} characters)");
    }

    /// <summary>
    /// `text[begin..end]`: the codepoints from `begin` up to, but without, `end` (<see cref="ToEnd"/> goes up to the last one). It is the
    /// one used for any range written between the brackets.
    /// </summary>
    [TqSliceOverload]
    public static string Slice(string text, int begin, int end)
    {
        if (begin < 0) throw new ArgumentOutOfRangeException(nameof(begin), $"The part starts at {begin}, before the string");
        if (end != ToEnd && end < begin) throw new ArgumentOutOfRangeException(nameof(end), $"The part ends at {end}, before it starts at {begin}");

        var position = 0;
        var from = -1;
        var to = -1;
        var offset = 0;

        foreach (var rune in text.EnumerateRunes())
        {
            if (position == begin) from = offset;
            if (position == end) { to = offset; break; }

            offset += rune.Utf16SequenceLength;
            position++;
        }

        // The end of the string is a place too: after its last codepoint.
        if (from < 0 && position == begin) from = offset;
        if (to < 0 && (end == ToEnd || position == end)) to = offset;

        if (from < 0) throw new ArgumentOutOfRangeException(nameof(begin), $"The part starts at {begin}, out of the string (it has {position} characters)");
        if (to < 0) throw new ArgumentOutOfRangeException(nameof(end), $"The part ends at {end}, out of the string (it has {position} characters)");

        return text.Substring(from, to - from);
    }

    /// <summary>`text[range]` where the range is a value, not written between the brackets: what it has can only be seen when running.</summary>
    [TqSliceOverload]
    public static string Slice<TIndex>(string text, Range<TIndex> range) where TIndex : IBinaryInteger<TIndex>, IMinMaxValue<TIndex>
    {
        if (range.Step != 1) throw new ArgumentException("A string is taken with a range without a step", nameof(range));

        var begin = int.CreateChecked(range.Start);
        var end = range.HasEnd ? int.CreateChecked(range.End) : ToEnd;
        return Slice(text, begin, end);
    }
}
