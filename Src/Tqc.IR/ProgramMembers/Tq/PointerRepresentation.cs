namespace Tqc.IR.ProgramMembers.Tq;

/// <summary>How a `*T` of a struct by value is kept: as a managed pointer, or as the object that has the struct.</summary>
public enum PointerRepresentation
{
    /// <summary>`ref T`: a pointer to where the struct is (the stack, a field, an element). It cannot be kept: it is a parameter or a local.</summary>
    Ref,

    /// <summary>`T.Ref`: a reference to the `Box`, the class that has the struct. It can be a field, an element, an argument of a generic type, and it is the one that has `*Base` and protocols.</summary>
    Box,
}

/// <summary>
/// What the compiler inferred of one `*T` (a parameter, a local, a field): `Ref` unless something needs the `Box`, with the first thing that
/// did, for the dumps and the editor. It spreads the way the others do: what flows into a `Box` is one too.
/// </summary>
public sealed class PointerSite
{
    public PointerRepresentation Representation { get; private set; } = PointerRepresentation.Ref;

    /// <summary>Why it is a `Box`; null while it is a `Ref`.</summary>
    public string? Reason { get; private set; }

    public bool IsBox => Representation == PointerRepresentation.Box;

    /// <summary>Makes it a `Box`; true if it was not (so the inference knows something changed).</summary>
    public bool MarkBox(string reason)
    {
        if (IsBox) return false;
        Representation = PointerRepresentation.Box;
        Reason = reason;
        return true;
    }

    public override string ToString() => IsBox ? $"box ({Reason})" : "ref";
}
