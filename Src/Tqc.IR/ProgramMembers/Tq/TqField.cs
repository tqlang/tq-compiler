using Tqc.Core;
using Tqc.IR.Nodes;
using Tqc.IR.References;

namespace Tqc.IR.ProgramMembers.Tq;

public class TqField(
    IrExpression? type,
    string name,
    IrExpression? value,
    SourceLocation location
) : IField, ITqMember
{
    public IReadOnlyList<TqAttribute> Attributes { get; set; } = [];
    public MemberAccess Access { get; set; } = MemberAccess.Default;
    public SourceLocation SourceLocation => location;
    public string Name => name;

    public IrExpression? Type { get; set; } = type;

    /// <summary>How the `*T` it is kept, when it is one of a struct by value (see <see cref="PointerSite"/>); set once the module is checked.</summary>
    public PointerSite? Pointer { get; set; }
    public IrExpression? Value { get; set; } = value;

    /// <summary>The type that the checker took from the value of a field declared without one; set once the module of the field is checked, so other modules see it.</summary>
    public ITypeRef? InferredType { get; set; }

    public override string ToString() => $"field {Name}";
}
