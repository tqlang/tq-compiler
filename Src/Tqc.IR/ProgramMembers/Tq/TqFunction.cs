using Tqc.Core;
using Tqc.IR.Nodes;

namespace Tqc.IR.ProgramMembers.Tq;

public class TqFunction(string name, SourceLocation location) : IMethod, ITqMember
{
    public IReadOnlyList<TqAttribute> Attributes { get; set; } = [];
    public MemberAccess Access { get; set; } = MemberAccess.Default;
    public SourceLocation SourceLocation => location;
    public string Name => name;
    public TqParameter[] Parameters { get; set; }
    public IrExpression? ReturnType { get; set; }

    public IrBody? Body { get; set; }

    /// <summary>What the compiler inferred about it, as `@readonly`: not written by anyone, set once the module is checked.</summary>
    public VirtualAttributes VirtualAttributes { get; } = new();

    /// <summary>The variables (locals and parameters) that a `destroy` of the body destroys: the backend keeps a flag of whether each one is alive.</summary>
    public HashSet<object> DeletedVariables { get; set; } = [];

    /// <summary>The variables declared with `∅` that have no value at some way out of the function (see `AssignmentChecker`): a bit of the mask says if they got one.</summary>
    public HashSet<object> UndefinedAtExit { get; set; } = [];

    /// <summary>How each local that is a `*T` of a struct by value is kept, by the key of <c>LifetimeChecker.VariableKey</c>.</summary>
    public Dictionary<object, PointerSite> PointerLocals { get; } = [];

    /// <summary>The struct it is declared in; null for a function of a namespace or of a typedef.</summary>
    public IObjectType? Owner { get; set; }

    public bool IsStatic => Has(BuiltinAttribute.Static);
    public bool IsConstructor => this is TqConstructor;

    /// <summary>No body in an `@abstract` struct or a `protocol`.</summary>
    public bool IsAbstract => Body == null && Owner is { IsAbstract: true };

    public bool CanBeOverridden => IsAbstract || Has(BuiltinAttribute.Virtual) || Has(BuiltinAttribute.Override);

    private bool Has(BuiltinAttribute kind) =>
        Attributes.OfType<TqBuiltinAttribute>().Any(attribute => attribute.Kind == kind);
    
    public override string ToString() => $"func {Name}";
}
