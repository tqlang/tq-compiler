namespace Tqc.Core;

public record struct SourceSpan(int LineStart, int ColStart, int LineEnd, int ColEnd)
{
    /// <summary>The span from the first start to the last end of the two, wherever each one is.</summary>
    public static SourceSpan operator +(SourceSpan a, SourceSpan b)
    {
        var aStartsFirst = (a.LineStart, a.ColStart).CompareTo((b.LineStart, b.ColStart)) <= 0;
        var aEndsLast = (a.LineEnd, a.ColEnd).CompareTo((b.LineEnd, b.ColEnd)) >= 0;

        var start = aStartsFirst ? a : b;
        var end = aEndsLast ? a : b;
        return new SourceSpan(start.LineStart, start.ColStart, end.LineEnd, end.ColEnd);
    }
}
