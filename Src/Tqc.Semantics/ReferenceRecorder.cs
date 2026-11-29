using Tqc.Core;
using Tqc.IR.References;

namespace Tqc.Semantics;

/// <summary>
/// What each name of the source was resolved to, as the binder and the type checker find it. It is only filled while one is
/// installed in <see cref="Current"/> (the language server does, to color names by what they are); otherwise nothing is recorded.
/// </summary>
public sealed class ReferenceRecorder
{
    /// <summary>The recorder of the analysis running on this thread, if there is one.</summary>
    [ThreadStatic] public static ReferenceRecorder? Current;

    /// <summary>The location is the one of the name itself, not of the expression it is part of.</summary>
    public List<(SourceLocation Location, Ref Reference)> References { get; } = [];

    internal static void Record(SourceLocation location, Ref reference) => Current?.References.Add((location, reference));
}
