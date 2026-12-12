using System.Text;

namespace Tq.Std.Types;

/// <summary>
/// The functions of `char`, which is where `Std.Types.Char` is: they are called on the type (`char.isDigit(c)`), with the codepoint as the
/// first argument. They are merged into the `char` that the compiler declares (see StdMerger), so they do not make a type of their own.
/// </summary>
[TqNamespace("Char")]
public static class Char
{
    [TqFunction] public static bool isDigit(Rune value) => Rune.IsDigit(value);
    [TqFunction] public static bool isLetter(Rune value) => Rune.IsLetter(value);
    [TqFunction] public static bool isLetterOrDigit(Rune value) => Rune.IsLetterOrDigit(value);
    [TqFunction] public static bool isWhiteSpace(Rune value) => Rune.IsWhiteSpace(value);
    [TqFunction] public static bool isUpper(Rune value) => Rune.IsUpper(value);
    [TqFunction] public static bool isLower(Rune value) => Rune.IsLower(value);
    [TqFunction] public static bool isPunctuation(Rune value) => Rune.IsPunctuation(value);
    [TqFunction] public static bool isControl(Rune value) => Rune.IsControl(value);

    /// <summary>The same letter in upper case, in the invariant culture.</summary>
    [TqFunction] public static Rune toUpper(Rune value) => Rune.ToUpperInvariant(value);

    /// <summary>The same letter in lower case, in the invariant culture.</summary>
    [TqFunction] public static Rune toLower(Rune value) => Rune.ToLowerInvariant(value);

    /// <summary>How many bytes the codepoint takes in UTF-8.</summary>
    [TqFunction] public static int utf8Length(Rune value) => value.Utf8SequenceLength;

    /// <summary>How many UTF-16 units the codepoint takes (what `System.String` stores it in): 1 or 2.</summary>
    [TqFunction] public static int utf16Length(Rune value) => value.Utf16SequenceLength;
}
