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
}
