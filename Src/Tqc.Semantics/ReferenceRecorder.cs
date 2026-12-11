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

    /// <summary>
    /// The type of the variables and constants (locals, fields, what a `for` declares), written or taken from their value, by where
    /// each one is declared (the file, as a full path, and the line and column where the declaration starts), written the way the
    /// language does.
    /// </summary>
    public Dictionary<(string File, int Line, int Column), string> DeclaredTypes { get; } = [];

    /// <summary>The name of the parameter that each argument of a call or of a `new` is passed to, by where the argument starts (the file, as a full path, and the line and column).</summary>
    public Dictionary<(string File, int Line, int Column), string> ArgumentNames { get; } = [];

    /// <summary>
    /// How to write a function that has no declaration in the source (a .NET method, an intrinsic), by where its name starts (the file, as a
    /// full path, and the line and column). Only the ones that were chosen by a call.
    /// </summary>
    public Dictionary<(string File, int Line, int Column), string> Signatures { get; } = [];

    /// <summary>The constructor that a `new` chose, written as `constructor(i32 value)`, by where the name of the type starts.</summary>
    public Dictionary<(string File, int Line, int Column), string> Constructors { get; } = [];

    internal static void RecordSignature(SourceLocation name, string signature)
    {
        if (Current == null || string.IsNullOrEmpty(name.filePath)) return;
        Current.Signatures[(Path.GetFullPath(name.filePath), name.span.LineStart, name.span.ColStart)] = signature;
    }

    internal static void RecordConstructor(SourceLocation type, string signature)
    {
        if (Current == null || string.IsNullOrEmpty(type.filePath)) return;
        Current.Constructors[(Path.GetFullPath(type.filePath), type.span.LineStart, type.span.ColStart)] = signature;
    }

    internal static void RecordArgumentName(SourceLocation argument, string parameter)
    {
        if (Current == null || string.IsNullOrEmpty(argument.filePath)) return;
        Current.ArgumentNames[(Path.GetFullPath(argument.filePath), argument.span.LineStart, argument.span.ColStart)] = parameter;
    }

    internal static void Record(SourceLocation location, Ref reference) => Current?.References.Add((location, reference));

    internal static void RecordDeclaredType(SourceLocation location, string type)
    {
        if (Current == null || string.IsNullOrEmpty(location.filePath)) return;
        Current.DeclaredTypes[(Path.GetFullPath(location.filePath), location.span.LineStart, location.span.ColStart)] = type;
    }
}
