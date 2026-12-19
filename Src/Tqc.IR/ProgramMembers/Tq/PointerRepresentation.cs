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

    /// <summary>The sites that what this one has flows into (a local it is assigned to, a parameter it is passed to).</summary>
    public HashSet<PointerSite> FlowsInto { get; } = [];

    /// <summary>Why the pointer is kept after the function (kept in a field, or flowing into something that is): null if it is not.</summary>
    public string? KeptReason { get; private set; }

    /// <summary>Why the pointer is what the function gives: null if it is not. A parameter that is returned is given back to whoever passed it, so it is no escape for them.</summary>
    public string? ReturnedReason { get; private set; }

    /// <summary>The site is a parameter.</summary>
    public bool IsParameter { get; set; }

    public string? EscapeReason => KeptReason ?? ReturnedReason;

    public bool Escapes => EscapeReason != null;

    public bool MarkKept(string reason)
    {
        if (KeptReason != null) return false;
        KeptReason = reason;
        return true;
    }

    public bool MarkReturned(string reason)
    {
        if (ReturnedReason != null) return false;
        ReturnedReason = reason;
        return true;
    }

    /// <summary>For the site that is the address of a struct that is a local (`&x`): the name and the place of the first `&x`.</summary>
    public string? AddressedVariable { get; set; }

    /// <summary>The site is the address of an item of an array (`&array[i]`): it is where the array has it, so it can only be a `ref`.</summary>
    public bool AddressedItem { get; set; }

    public Tqc.Core.SourceLocation AddressedAt { get; set; }

    public override string ToString() => IsBox ? $"box ({Reason})" : "ref";
}
