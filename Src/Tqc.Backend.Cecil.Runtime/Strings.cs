using System;
using System.Text;

namespace Tq;

/// <summary>What a string is to Tq: a sequence of Unicode codepoints (<c>char</c>), not of the UTF-16 units .NET stores it in.</summary>
[TqRole(TqRoleKind.Strings)]
public static class Strings
{
    /// <summary>The number of codepoints of the string.</summary>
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
}
