using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using Tq.Builtin;
using Tq.Std.Fmt;
using Tq.Std.Io;
using TqStringBuilder = Tq.Std.Fmt.StringBuilder;

namespace Tq;

[TqRole(TqRoleKind.Formatter)]
public sealed class TqFormatter : IFormatProvider, ICustomFormatter
{
    public static readonly TqFormatter Instance = new();
    
    public object? GetFormat(Type? formatType) => formatType == typeof(ICustomFormatter) ? this : null;
    
    [TqRole(TqRoleKind.FormatObject)]
    public static string Format(object? value) => Instance.Format(null, value, Instance);
    
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [TqRole(TqRoleKind.FormatBool)]
    public static string Format(bool value) => value ? "true" : "false";
    
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [TqRole(TqRoleKind.FormatNullableBool)]
    public static string Format(bool? value) => value.GetValueOrDefault() ? "true" : (value.HasValue ? "false" : string.Empty);

    [TqRole(TqRoleKind.FormatValue)]
    public static string FormatValue<T>(T value)
    {
        if (typeof(T) == typeof(bool)) return Format(Unsafe.As<T, bool>(ref value));
        if (typeof(T) == typeof(bool?)) return Format(Unsafe.As<T, bool?>(ref value));
        
        if (value is IFormattable formattable)
            return formattable.ToString(null, Instance);

        return value?.ToString() ?? string.Empty;
    }

    [TqRole(TqRoleKind.FormatArray)]
    public static string Format<T>(T[] array) => FormatSpan(new ReadOnlySpan<T>(array));
    public static string Format<T>(Span<T> span) => FormatSpan(span);
    public static string Format<T>(Memory<T> mem) => FormatSpan(mem.Span);
    public static string Format<T>(Slice<T> slice) => FormatSpan(slice.Span);
    public static string Format<T>(ReadOnlySpan<T> span) => FormatSpan(span);
    public static string Format<T>(ReadOnlyMemory<T> mem) => FormatSpan(mem.Span);
    [TqRole(TqRoleKind.FormatFormattable)]
    public static string Format(Formattable formattable) => Format(formattable, default);
    public static string Format(Formattable formattable, FormatSpec formatSpec)
    {
        // The writer is the protocol, so the builder is boxed once and what is written goes to that box, which is where the text is read from.
        TextWriter writer = new TqStringBuilder();
        formattable.format(writer.AsRef(), formatSpec);
        return ((TqStringBuilder)writer).toOwnedString();
    }
    
    public string Format(string? format, object? arg, IFormatProvider? formatProvider)
    {
        return arg switch
        {
            null         => string.Empty,
            bool boolean => Format(boolean),
            Array a      => FormatArray(a),
            IFormattable formattable => formattable.ToString(format, formatProvider),
            _                        => arg.ToString() ?? string.Empty,
        };
    }

    private static string FormatArray(Array array)
    {
        return array switch
        {
            bool[] a    => FormatSpan(a),
            byte[] a    => FormatSpan(a),
            sbyte[] a   => FormatSpan(a),
            short[] a   => FormatSpan(a),
            ushort[] a  => FormatSpan(a),
            int[] a     => FormatSpan(a),
            uint[] a    => FormatSpan(a),
            long[] a    => FormatSpan(a),
            ulong[] a   => FormatSpan(a),
            char[] a    => FormatSpan(a),
            float[] a   => FormatSpan(a),
            double[] a  => FormatSpan(a),
            decimal[] a => FormatSpan(a),
            string[] a  => FormatSpan<string?>(a),
            object[] a  => FormatSpan<object?>(a),
            _           => FormatArrayFallback(array),
        };
    }

    private static string FormatSpan<T>(ReadOnlySpan<T> span)
    {
        if (span.IsEmpty) return "[]";
        
        var literalLength = 2 + Math.Max(0, span.Length - 1) * 2;
        var text = new DefaultInterpolatedStringHandler(literalLength, span.Length);

        text.AppendLiteral("[");
        for (var i = 0; i < span.Length; i++)
        {
            if (i != 0) text.AppendLiteral(", ");
            Append(ref text, span[i]);
        }
        text.AppendLiteral("]");
        return text.ToStringAndClear();
    }

    private static string FormatArrayFallback(Array array)
    {
        if (array.Length == 0) return "[]";
        
        var literalLength = 2 + Math.Max(0, array.Length - 1) * 2;
        var text = new DefaultInterpolatedStringHandler(literalLength, array.Length);

        text.AppendLiteral("[");
        for (var i = 0; i < array.Length; i++)
        {
            if (i != 0) text.AppendLiteral(", ");
            Append(ref text, array.GetValue(i));
        }
        text.AppendLiteral("]");
        return text.ToStringAndClear();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Append<T>(ref DefaultInterpolatedStringHandler text, T value)
    {
        if (typeof(T) == typeof(bool)) text.AppendLiteral(Format(System.Runtime.CompilerServices.Unsafe.As<T, bool>(ref value)));
        else if (typeof(T) == typeof(bool?)) text.AppendLiteral(Format(System.Runtime.CompilerServices.Unsafe.As<T, bool?>(ref value)));
        else text.AppendFormatted(value);
    }

    #region With a format (`\{x | width = 4}`)

    private const string Indent = "    ";

    /// <summary>A value with the format of its stage; the stage that is next (`items`) is the format of what the value holds.</summary>
    [TqRole(TqRoleKind.FormatValueSpec)]
    public static string FormatValue<T>(T value, FormatSpec spec)
    {
        if (value is null) return Pad(string.Empty, spec);
        if (typeof(T) == typeof(bool)) return Pad(Format(Unsafe.As<T, bool>(ref value)), spec);
        if (typeof(T) == typeof(bool?)) return Pad(Format(Unsafe.As<T, bool?>(ref value)), spec);

        // What writes itself decides what the format means, padding included.
        if (value is Formattable formattable) return Format(formattable, spec);
        if (value is Array array) return FormatArrayObject(array, spec);
        if (value is string text) return Pad(text, spec);

        return Pad(FormatNumber(value, spec), spec);
    }

    [TqRole(TqRoleKind.FormatArraySpec)]
    public static string Format<T>(T[] array, FormatSpec spec) => FormatSpan(new ReadOnlySpan<T>(array), spec);
    public static string Format<T>(Span<T> span, FormatSpec spec) => FormatSpan(span, spec);
    public static string Format<T>(Memory<T> mem, FormatSpec spec) => FormatSpan(mem.Span, spec);
    public static string Format<T>(Slice<T> slice, FormatSpec spec) => FormatSpan(slice.Span, spec);
    public static string Format<T>(ReadOnlySpan<T> span, FormatSpec spec) => FormatSpan(span, spec);
    public static string Format<T>(ReadOnlyMemory<T> mem, FormatSpec spec) => FormatSpan(mem.Span, spec);

    private static string FormatArrayObject(Array array, FormatSpec spec)
    {
        var items = new string[array.Length];
        var itemSpec = spec.items();
        for (var i = 0; i < items.Length; i++) items[i] = FormatElement(array.GetValue(i), itemSpec);
        return Join(items, spec);
    }

    private static string FormatSpan<T>(ReadOnlySpan<T> span, FormatSpec spec)
    {
        var items = new string[span.Length];
        var itemSpec = spec.items();
        for (var i = 0; i < items.Length; i++) items[i] = FormatValue(span[i], itemSpec);
        return Join(items, spec);
    }

    private static string FormatElement(object? value, FormatSpec spec) => value switch
    {
        null => Pad(string.Empty, spec),
        bool boolean => Pad(Format(boolean), spec),
        _ => FormatValue<object>(value, spec),
    };

    /// <summary>The items between brackets: all in a line, or one for each line (what has many lines is indented with the item).</summary>
    private static string Join(string[] items, FormatSpec spec)
    {
        if (items.Length == 0) return "[]";

        var text = new System.Text.StringBuilder();
        text.Append('[');
        if (spec.fancy)
        {
            var separator = string.IsNullOrEmpty(spec.presentation) ? "," : spec.presentation;
            for (var i = 0; i < items.Length; i++)
            {
                text.Append('\n').Append(Indent).Append(items[i].Replace("\n", "\n" + Indent));
                if (i != items.Length - 1) text.Append(separator);
            }
            text.Append('\n');
        }
        else
        {
            var separator = string.IsNullOrEmpty(spec.presentation) ? ", " : spec.presentation;
            for (var i = 0; i < items.Length; i++)
            {
                if (i != 0) text.Append(separator);
                text.Append(items[i]);
            }
        }
        text.Append(']');
        return text.ToString();
    }

    /// <summary>The text of a number (or any other value that .NET formats) as the format asks: radix, digits after the point and sign.</summary>
    private static string FormatNumber(object value, FormatSpec spec)
    {
        var presentation = spec.presentation;
        string text;

        if (presentation is "x" or "X" or "b" or "o" && TryRadix(value, presentation, spec.fancy, out var radix)) text = radix;
        else if (value is IFormattable formattable)
        {
            // What the .NET type formats by its own format string: the presentation is it (`E3`, `yyyy-MM-dd`, `N`); with a precision,
            // a letter alone takes it as its digits (`e` and `.3` are `e3`), and with no presentation a float or a decimal has `F`.
            var format = string.IsNullOrEmpty(presentation) ? null : presentation;
            if (spec.hasPrecision)
            {
                if (format is { Length: 1 }) format += spec.precision;
                else if (format == null && value is float or double or decimal or Half) format = "F" + spec.precision;
            }

            try { text = formattable.ToString(format, Instance); }
            catch (FormatException) { text = formattable.ToString(null, Instance); }
        }
        else text = value.ToString() ?? string.Empty;

        if (spec.showSign && !text.StartsWith('-') && !text.StartsWith('+') && IsNumber(value)) text = "+" + text;
        return text;
    }

    private static bool IsNumber(object value) => value is sbyte or byte or short or ushort or int or uint or long or ulong or nint or nuint or Half or float or double or decimal;

    private static bool TryRadix(object value, string presentation, bool prefix, out string text)
    {
        // The bits of the value, with the width of its type: the negative ones are written as they are stored.
        ulong bits;
        switch (value)
        {
            case sbyte v:  bits = (byte)v; break;
            case byte v:   bits = v; break;
            case short v:  bits = (ushort)v; break;
            case ushort v: bits = v; break;
            case int v:    bits = (uint)v; break;
            case uint v:   bits = v; break;
            case long v:   bits = (ulong)v; break;
            case ulong v:  bits = v; break;
            case nint v:   bits = (ulong)v; break;
            case nuint v:  bits = v; break;
            default: text = string.Empty; return false;
        }

        text = presentation switch
        {
            "x" => bits.ToString("x"),
            "X" => bits.ToString("X"),
            "b" => Convert.ToString((long)bits, 2),
            _     => Convert.ToString((long)bits, 8),
        };
        if (prefix) text = (presentation switch { "x" or "X" => "0x", "b" => "0b", _ => "0o" }) + text;
        return true;
    }

    /// <summary>The text with at least `width` characters: the fill (a space by default) is put where the alignment says.</summary>
    private static string Pad(string text, FormatSpec spec)
    {
        var missing = spec.width - text.Length;
        if (missing <= 0) return text;

        var fill = spec.fill.Value == 0 ? " " : spec.fill.ToString();
        string Fill(int count) => count == 1 ? fill : string.Concat(Enumerable.Repeat(fill, count));

        return spec.alignment switch
        {
            FormatAlignment.Right  => Fill(missing) + text,
            FormatAlignment.Center => Fill(missing / 2) + text + Fill(missing - missing / 2),
            _                      => text + Fill(missing),
        };
    }

    #endregion
}
