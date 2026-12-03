using System;
using System.Numerics;

namespace Tq.Builtin;

/// <summary>
/// The operators of integers that have no instruction in .NET: `+|`, `-|`, `*|` (saturated), `/_`, `/^` (division that
/// rounds down and up) and `**`, `**%`, `**|` (power). The compiler calls them with the integer type as the argument.
/// </summary>
[TqRole(TqRoleKind.Ops)]
public static class Ops
{
    public static T AddOnBounds<T>(T a, T b) where T : IBinaryInteger<T>, IMinMaxValue<T>
    {
        var result = unchecked(a + b);
        var overflow = T.IsNegative(b) ? result > a : result < a;
        return overflow ? (T.IsNegative(b) ? T.MinValue : T.MaxValue) : result;
    }

    public static T SubOnBounds<T>(T a, T b) where T : IBinaryInteger<T>, IMinMaxValue<T>
    {
        var result = unchecked(a - b);
        var overflow = T.IsNegative(b) ? result < a : result > a;
        return overflow ? (T.IsNegative(b) ? T.MaxValue : T.MinValue) : result;
    }

    public static T MulOnBounds<T>(T a, T b) where T : IBinaryInteger<T>, IMinMaxValue<T>
    {
        try { return checked(a * b); }
        catch (OverflowException) { return T.IsNegative(a) != T.IsNegative(b) ? T.MinValue : T.MaxValue; }
    }

    /// <summary>`a /_ b`: the quotient rounded toward negative infinity.</summary>
    public static T DivFloor<T>(T a, T b) where T : IBinaryInteger<T>
    {
        var quotient = a / b;
        var rest = a % b;
        return rest != T.Zero && T.IsNegative(rest) != T.IsNegative(b) ? quotient - T.One : quotient;
    }

    /// <summary>`a /^ b`: the quotient rounded toward positive infinity.</summary>
    public static T DivCeil<T>(T a, T b) where T : IBinaryInteger<T>
    {
        var quotient = a / b;
        var rest = a % b;
        return rest != T.Zero && T.IsNegative(rest) == T.IsNegative(b) ? quotient + T.One : quotient;
    }

    /// <summary>`**`: throws when the result does not fit.</summary>
    public static T Pow<T>(T a, T b) where T : IBinaryInteger<T>, IMinMaxValue<T> => Power(a, b, 0);

    /// <summary>`**%`: cuts the result to the size of the type.</summary>
    public static T PowWrap<T>(T a, T b) where T : IBinaryInteger<T>, IMinMaxValue<T> => Power(a, b, 1);

    /// <summary>`**|`: cuts at the bounds of the type.</summary>
    public static T PowOnBounds<T>(T a, T b) where T : IBinaryInteger<T>, IMinMaxValue<T> => Power(a, b, 2);

    private static T Multiply<T>(T a, T b, int mode) where T : IBinaryInteger<T>, IMinMaxValue<T> => mode switch
    {
        0 => checked(a * b),
        1 => unchecked(a * b),
        _ => MulOnBounds(a, b),
    };

    /// <summary>By squaring: no allocation, and exact.</summary>
    private static T Power<T>(T factor, T exponent, int mode) where T : IBinaryInteger<T>, IMinMaxValue<T>
    {
        if (T.IsNegative(exponent)) throw new OverflowException("The exponent of an integer power must not be negative");

        var result = T.One;
        while (true)
        {
            if ((exponent & T.One) != T.Zero) result = Multiply(result, factor, mode);
            exponent >>= 1;
            if (exponent == T.Zero) return result;
            factor = Multiply(factor, factor, mode);
        }
    }
}
