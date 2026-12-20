using Tqc.IR.Nodes;

namespace Tqc.IR.ProgramMembers.Tq;

public record TqParameter
{
    public bool Lazy { get; init; }

    /// <summary>`@consume`: the function takes the value, which is its own from then on (it destroys it, keeps it or returns it); the variable of the caller is dead after the call.</summary>
    public bool Consume { get; init; }
    public IrExpression Type { get; set; }
    public string Name { get; init; }
    public IrExpression? DefaultValue { get; set; }

    /// <summary>How the `*T` it is kept, when it is one of a struct by value (see <see cref="PointerSite"/>); set once the module is checked.</summary>
    public PointerSite? Pointer { get; set; }

    public TqParameter(
        IrExpression type,
        string name,
        IrExpression? defaultValue = null,
        bool lazy = false
    )
    {
        Lazy = lazy;
        Type = type;
        Name = name;
        DefaultValue = defaultValue;
    }

    // Each parameter is its own: the `T` of `List` and the `T` of `IEnumerable` have the same name and the same type, and
    // are not the same parameter. With the equality of a record they would be, and the instance table would join
    // `IEnumerator(T)` of one with the one of the other.
    public virtual bool Equals(TqParameter? other) => ReferenceEquals(this, other);
    public override int GetHashCode() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);
}
