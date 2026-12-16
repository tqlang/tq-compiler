using System;
using System.Text;

namespace Tq.Std.Fmt;

[TqTypedef]
public enum FormatAlignment
{
    Default = 0,
    Left = 0,
    Right,
    Center,
}

[TqStruct]
public struct FormatSpec
{
    [TqField] public bool fancy;
    [TqField] public string? presentation;
    
    // Alignment and padding
    [TqField] public FormatAlignment alignment;
    [TqField] public int width;
    [TqField] public Rune fill;
    
    // Numeric formatting
    [TqField] public int precision;
    [TqField] public bool showSign;
    /// <summary>If `precision` was asked for: `0` is a number of digits too.</summary>
    [TqField] public bool hasPrecision;

    // Of what holds other values (arrays, slices)
    /// <summary>One item for each line, between the delimiters, instead of all in one.</summary>
    [TqField] public bool lines;
    /// <summary>What is written between two items. By default it is `, ` (and a line feed after the `,` in `lines`).</summary>
    [TqField] public string? separator;

    /// <summary>How the items are formatted, in [0], and how what they hold is formatted inside that. Not in the language: it is read by `items()`.</summary>
    internal FormatSpec[]? nested;

    /// <summary>The format of what this value holds, the items of an array: the next stage of the interpolation. By default, none.</summary>
    [TqFunction] public FormatSpec items() => nested is { Length: > 0 } ? nested[0] : default;

    /// <summary>What the compiler calls for the stage of a format that is written in an interpolation.</summary>
    public static FormatSpec Make(bool fancy, string? presentation, int alignment, int width, int fill, int precision, bool showSign, bool lines, string? separator) => new()
    {
        fancy = fancy,
        presentation = presentation,
        alignment = (FormatAlignment)alignment,
        width = width,
        fill = new Rune(fill == 0 ? ' ' : fill),
        precision = Math.Max(precision, 0),
        hasPrecision = precision >= 0,
        showSign = showSign,
        lines = lines,
        separator = separator,
    };

    /// <summary>This format, with the one that is for its items.</summary>
    public static FormatSpec WithItems(FormatSpec spec, FormatSpec items)
    {
        spec.nested = [items];
        return spec;
    }
}
