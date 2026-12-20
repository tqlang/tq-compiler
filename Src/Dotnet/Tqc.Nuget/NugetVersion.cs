namespace Tqc.Nuget;

/// <summary>A version of NuGet (`1.2.3`, `1.2.3.4`, `1.2.3-beta.1`, `1.2.3+build`), with the order the packages follow.</summary>
public sealed class NugetVersion : IComparable<NugetVersion>
{
    private readonly int[] _numbers;
    private readonly string[] _prerelease;

    public string Text { get; }

    private NugetVersion(string text, int[] numbers, string[] prerelease)
    {
        Text = text;
        _numbers = numbers;
        _prerelease = prerelease;
    }

    public static NugetVersion Parse(string text) =>
        TryParse(text, out var version) ? version : throw new FormatException($"Invalid package version '{text}'.");

    public static bool TryParse(string text, out NugetVersion version)
    {
        version = null!;
        var clean = text.Trim();
        var plus = clean.IndexOf('+');
        if (plus >= 0) clean = clean[..plus];

        var dash = clean.IndexOf('-');
        var prerelease = dash >= 0 ? clean[(dash + 1)..].Split('.') : [];
        var core = dash >= 0 ? clean[..dash] : clean;

        var parts = core.Split('.');
        if (parts.Length is < 1 or > 4) return false;

        var numbers = new int[4];
        for (var i = 0; i < parts.Length; i++)
            if (!int.TryParse(parts[i], out numbers[i]) || numbers[i] < 0) return false;

        version = new NugetVersion(clean, numbers, prerelease);
        return true;
    }

    public int CompareTo(NugetVersion? other)
    {
        if (other is null) return 1;

        for (var i = 0; i < 4; i++)
        {
            var difference = _numbers[i].CompareTo(other._numbers[i]);
            if (difference != 0) return difference;
        }

        // A release is newer than its prereleases.
        if (_prerelease.Length == 0) return other._prerelease.Length == 0 ? 0 : 1;
        if (other._prerelease.Length == 0) return -1;

        for (var i = 0; i < Math.Min(_prerelease.Length, other._prerelease.Length); i++)
        {
            var left = _prerelease[i];
            var right = other._prerelease[i];
            var leftNumber = int.TryParse(left, out var leftValue);
            var rightNumber = int.TryParse(right, out var rightValue);

            var difference = leftNumber && rightNumber ? leftValue.CompareTo(rightValue)
                : leftNumber ? -1
                : rightNumber ? 1
                : string.CompareOrdinal(left, right);
            if (difference != 0) return difference;
        }
        return _prerelease.Length.CompareTo(other._prerelease.Length);
    }

    /// <summary>
    /// The least version a range accepts: `1.0` and `[1.0, 2.0)` and `(1.0,)` all say 1.0. Null when the range has no lower limit.
    /// </summary>
    public static NugetVersion? MinimumOf(string range)
    {
        var text = range.Trim();
        if (text.Length == 0) return null;

        if (text[0] is '[' or '(')
        {
            var inside = text.Trim('[', ']', '(', ')');
            var lower = inside.Split(',')[0].Trim();
            return lower.Length == 0 ? null : Parse(lower);
        }

        return Parse(text);
    }

    public override string ToString() => Text;
}
