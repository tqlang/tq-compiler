using Tqc.Core;

namespace Tqc.IR.Nodes;

// The operations that give a value to more than one name: who has it, who destroys it, and what a name stands for.
// The type checker adds them where it knows (see design/posse-e-destrutores.md); the backend runs them.

/// <summary>What a name (a variable, a field, an element) is to the value it holds at a place of the code.</summary>
public enum Ownership
{
    /// <summary>It has the value: it destroys it where it goes out of scope.</summary>
    Owned,

    /// <summary>It is the value of another name: it destroys nothing, and a write to either is a copy that was not made yet.</summary>
    Alias,

    /// <summary>A copy that does not own the value: the owner is another name, which may stop being before this one (it may be left hanging).</summary>
    Borrowed,

    /// <summary>The value was given to another name: this one cannot be used until it is assigned.</summary>
    Moved,

    /// <summary>Which one of the above it is is only known when the code runs (a flag of the variable says it).</summary>
    Maybe,
}

/// <summary>
/// `let b = a` that is only another name for `a`: `Name` has no place of its own, every use of it is a use of `Original`. The type checker
/// only makes one where nothing writes to either while the two are alive; where something does, it makes an <see cref="IrCopy"/>.
/// </summary>
public record IrAlias(SourceLocation Location, IrLocal Name, IrExpression Original) : IrStatement(Location);

/// <summary>
/// A copy that is a value of its own, made where an alias cannot be kept (a write to one of the two, or an origin that is not one variable).
/// </summary>
public record IrCopy(SourceLocation Location, IrExpression Source) : IrExpression(Location);

/// <summary>
/// The ownership of what `Source` holds goes to `Target` (a variable, a field or an element, which destroys it from now on). With
/// `SourceStaysAlive` the source can still be read, as a <see cref="Ownership.Borrowed"/> copy; otherwise it is <see cref="Ownership.Moved"/>.
/// The type checker writes it where the source is not used again, so `s.field = x` needs no keyword.
/// </summary>
public record IrMove(SourceLocation Location, IrExpression Target, IrExpression Source, bool SourceStaysAlive = false) : IrStatement(Location);

/// <summary>Sets the flag that says if a variable owns its value, where that is only known when the code runs (<see cref="Ownership.Maybe"/>).</summary>
public record IrSetOwner(SourceLocation Location, IrExpression Variable, bool Owns) : IrStatement(Location);

/// <summary>What the type checker knows of the ownership of each name at the places of the code that read or write it.</summary>
public sealed class OwnershipTable
{
    private readonly Dictionary<IrNode, Ownership> _states = new(ReferenceEqualityComparer.Instance);

    /// <summary>What the name written at <paramref name="use"/> is when the code gets there; <see cref="Ownership.Owned"/> when nothing was said.</summary>
    public Ownership At(IrNode use) => _states.TryGetValue(use, out var state) ? state : Ownership.Owned;

    public void Set(IrNode use, Ownership state) => _states[use] = state;

    public bool IsShared(IrNode use) => At(use) is Ownership.Alias or Ownership.Borrowed or Ownership.Maybe;
}
