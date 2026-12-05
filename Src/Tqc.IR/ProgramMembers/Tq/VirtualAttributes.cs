namespace Tqc.IR.ProgramMembers.Tq;

/// <summary>
/// What the compiler knows about a member that nobody wrote. They are not in the source: the compiler infers them from the code and
/// the other passes (and the editor) read them as a summary of a function.
/// </summary>
public enum VirtualAttribute
{
    /// <summary>`@readonly`: the method does not write to `this` (nor to anything reached through it) and calls only methods that do not.</summary>
    ReadOnly,

    /// <summary>The opposite, with the reason: the method writes to `this`, or calls one that does.</summary>
    Mutates,
}

/// <summary>The virtual attributes of one member, each with what made the compiler infer it (for the dumps and the editor).</summary>
public sealed class VirtualAttributes
{
    private readonly Dictionary<VirtualAttribute, string> _reasons = [];

    public bool Has(VirtualAttribute attribute) => _reasons.ContainsKey(attribute);

    public bool IsReadOnly => Has(VirtualAttribute.ReadOnly);

    public IEnumerable<VirtualAttribute> All => _reasons.Keys;

    /// <summary>Why the attribute was inferred; null if it was not.</summary>
    public string? ReasonOf(VirtualAttribute attribute) => _reasons.GetValueOrDefault(attribute);

    public void Set(VirtualAttribute attribute, string reason) => _reasons[attribute] = reason;

    public void Remove(VirtualAttribute attribute) => _reasons.Remove(attribute);

    /// <summary>`@readonly`, as it is written in the dumps.</summary>
    public static string Name(VirtualAttribute attribute) => "@" + attribute.ToString().ToLowerInvariant();

    public override string ToString() => string.Join(" ", All.Select(Name));
}
