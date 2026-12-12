using System;
using System.Collections;
using System.Collections.Generic;
using System.Numerics;

namespace Tq.Builtin;

/// <summary>
/// What a function of the runtime that takes a range of any integer type needs of it (`Std.Types.String.slice`): the bounds, as a number that
/// holds them all.
/// </summary>
public interface IRangeBounds
{
    Int128 First { get; }
    Int128 Last { get; }
    bool HasEnd { get; }
    int Step { get; }
}

/// <summary>
/// What `start..end:step` is: `Start`, then `Step` more each time, while `End` is not reached (it is not part of the
/// range). A negative step goes down. Without an end it goes on up to the last value that `T` has in its direction.
/// </summary>
[TqRole(TqRoleKind.Range)]
public readonly struct Range<T> : IEnumerable<T>, IRangeBounds where T : IBinaryInteger<T>, IMinMaxValue<T>
{
    Int128 IRangeBounds.First => Int128.CreateChecked(Start);
    Int128 IRangeBounds.Last => Int128.CreateChecked(End);
    bool IRangeBounds.HasEnd => HasEnd;
    int IRangeBounds.Step => Step;

    public readonly T Start;

    /// <summary>The end, if <see cref="HasEnd"/>.</summary>
    public readonly T End;

    public readonly int Step;
    public readonly bool HasEnd;

    public Range(T start, T end, int step)
    {
        if (step == 0) throw new ArgumentOutOfRangeException(nameof(step), "The step of a range cannot be 0");

        Start  = start;
        End    = end;
        Step   = step;
        HasEnd = true;
    }

    /// <summary>A range without an end.</summary>
    public Range(T start, int step)
    {
        if (step == 0) throw new ArgumentOutOfRangeException(nameof(step), "The step of a range cannot be 0");

        Start  = start;
        End    = T.Zero;
        Step   = step;
        HasEnd = false;
    }

    public Enumerator GetEnumerator() => new(this);

    IEnumerator<T> IEnumerable<T>.GetEnumerator() => GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public override string ToString()
    {
        var text = HasEnd ? $"{Start}..{End}" : $"{Start}..*";
        return Step == 1 ? text : $"{text}:{Step}";
    }

    public struct Enumerator : IEnumerator<T>
    {
        private readonly Range<T> _range;
        private T _next;
        private T _current;
        private bool _done;

        public Enumerator(Range<T> range)
        {
            _range   = range;
            _next    = range.Start;
            _current = range.Start;

            // A range that has no step (`default`) or that starts at or after its end has nothing.
            _done = range.Step == 0 || range.HasEnd && (range.Step > 0 ? range.Start >= range.End : range.Start <= range.End);
        }

        public readonly T Current => _current;
        readonly object IEnumerator.Current => _current;

        public bool MoveNext()
        {
            if (_done) return false;
            _current = _next;

            // How far the limit is, and how far the next value would be. The subtraction is exact in 128 bits for any
            // type, so nothing wraps around when the limit is close to the last value of `T`.
            var step = _range.Step;
            var up = step > 0;
            var limit = _range.HasEnd ? _range.End : up ? T.MaxValue : T.MinValue;

            var here = UInt128.CreateTruncating(_current);
            var there = UInt128.CreateTruncating(limit);
            var left = up ? there - here : here - there;
            var length = up ? (UInt128)(uint)step : (UInt128)(uint)(-(step + 1)) + 1;

            // The end is not part of the range; the last value of `T` is, when there is no end.
            if (_range.HasEnd ? length >= left : length > left) _done = true;
            else _next = T.CreateTruncating(up ? here + length : here - length);

            return true;
        }

        public void Reset() => this = new Enumerator(_range);

        public readonly void Dispose() { }
    }
}
