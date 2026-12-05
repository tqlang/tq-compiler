namespace Tqc.Nuget;

/// <summary>Which folder of a package (`lib/net8.0`, `lib/netstandard2.0`...) a program of a target can use.</summary>
public static class TargetFramework
{
    /// <summary>The oldest runtime the compiler generates code for; the one it uses is the newest that is installed (`Tqc.Dotnet.DotnetInstallation`).</summary>
    public const string Default = "net10.0";

    /// <summary>
    /// The best of the frameworks that the target can use: the newest `netX.Y` (5 or more) not newer than the target, then `netcoreappX.Y`,
    /// then `netstandardX.Y`, newest first. A framework with a platform (`net8.0-windows`) or of .NET Framework (`net48`) is not one of them.
    /// Null when none can be used.
    /// </summary>
    public static string? Best(IEnumerable<string> candidates, string target = Default)
    {
        var targetVersion = VersionOf(target, "net") ?? new Version(10, 0);

        string? best = null;
        var bestRank = (-1, new Version());
        foreach (var candidate in candidates)
        {
            var rank = RankOf(candidate, targetVersion);
            if (rank is not { } found) continue;
            if (found.Family > bestRank.Item1 || (found.Family == bestRank.Item1 && found.Version > bestRank.Item2))
            {
                best = candidate;
                bestRank = (found.Family, found.Version);
            }
        }
        return best;
    }

    private static (int Family, Version Version)? RankOf(string framework, Version target)
    {
        var name = framework.ToLowerInvariant();

        if (VersionOf(name, "netstandard") is { } standard) return standard <= new Version(2, 1) ? (0, standard) : null;
        if (VersionOf(name, "netcoreapp") is { } core) return core <= new Version(3, 1) ? (1, core) : null;
        if (VersionOf(name, "net") is { } modern && modern.Major >= 5 && modern <= target) return (2, modern);
        return null;
    }

    /// <summary>`net8.0` is 8.0 for the prefix `net`. Anything after the number (`-windows`) makes it not match; `net48` does not either.</summary>
    private static Version? VersionOf(string framework, string prefix)
    {
        if (!framework.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        var rest = framework[prefix.Length..];
        if (!rest.Contains('.')) return null;
        return Version.TryParse(rest, out var version) ? version : null;
    }
}
