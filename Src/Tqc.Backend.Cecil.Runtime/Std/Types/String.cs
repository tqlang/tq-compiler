using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using Tq.Builtin;

namespace Tq.Std.Types;

/// <summary>
/// The functions of `string`, which is where `Std.Types.String` is, as for `char`: the ones of the type are called on it (`string.x(..)`) and
/// the ones of a value are extension methods (`text.len`, `text[i]`, `text[begin..end]`). A string is a sequence of Unicode codepoints
/// (<c>char</c>), not of the UTF-16 units that .NET stores it in, so all of them count in codepoints. It is merged into the `string` that the
/// compiler declares (see StdMerger).
/// </summary>
[TqNamespace("String")]
public static class String
{
    /// <summary>The `end` of a slice with no end (`text[2..*]`): up to the last codepoint.</summary>
    public const int ToEnd = int.MaxValue;

    /// <summary>The number of codepoints of the string: `text.len`.</summary>
    [TqFunction, TqGetter]
    public static int len(this string text)
    {
        var count = 0;
        foreach (var _ in text.EnumerateRunes()) count++;
        return count;
    }

    /// <summary>The codepoint at the position (counted in codepoints): `text[index]`. A position out of the string is an error.</summary>
    [TqFunction, TqIndexer]
    public static Rune runeAt(this string text, int index)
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
    /// one used for any range that is written between the brackets.
    /// </summary>
    [TqFunction, TqSliceOverload]
    public static string slice(this string text, int begin, int end)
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

    /// <summary>
    /// `text[range]` where the range is a value, not written between the brackets: what it has can only be seen when running. `TRange` is the
    /// type of the range (`Range(i32)`, `Range(u8)`...).
    /// </summary>
    [TqFunction, TqSliceOverload]
    public static string slice<TRange>(this string text, TRange range) where TRange : IRangeBounds
    {
        if (range.Step != 1) throw new ArgumentException("A string is taken with a range without a step", nameof(range));

        var begin = int.CreateChecked(range.First);
        var end = range.HasEnd ? int.CreateChecked(range.Last) : ToEnd;
        return slice(text, begin, end);
    }
}
