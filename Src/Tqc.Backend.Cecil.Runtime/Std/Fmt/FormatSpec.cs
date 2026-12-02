using System.Text;

namespace Tq.Std.Fmt;

[TqTypedef]
public enum FormatAlignment
{
    Default,
    Left,
    Right,
    Center,
}

[TqStruct]
public struct FormatSpec
{
    public bool alternate;
    public string? presentation;
    
    // Alignment and padding
    public FormatAlignment alignment;
    public int width;
    public Rune fill;
    
    // Numeric formatting
    public int precision;
    public bool showSign;
}
