namespace Tqc.Build.Model;

/// <summary>A `[[nuget]]` of the build file: a package (and, with it, what it depends on) to be downloaded. A module refers to it as `nuget : Name`.</summary>
public sealed record NugetPackage(string Name, string Version, string? Source = null);
