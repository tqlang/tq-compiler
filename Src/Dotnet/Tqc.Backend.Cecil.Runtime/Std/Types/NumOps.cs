using System;
using System.Globalization;

namespace Tq.Std.Types;

[TqNamespace("NumOps")]
public static class NumOps
{
    [TqFunction]
    public static ushort u16FromString(string s)
    {
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return ushort.Parse(s.AsSpan(2), NumberStyles.AllowHexSpecifier);

        if (s.StartsWith("0b", StringComparison.OrdinalIgnoreCase))
            return ushort.Parse(s.AsSpan(2), NumberStyles.BinaryNumber);

        return ushort.Parse(s, NumberStyles.None);
    }
}
