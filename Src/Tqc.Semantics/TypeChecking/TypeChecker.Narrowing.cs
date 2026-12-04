using Tqc.IR.Nodes;
using Tqc.IR.ProgramMembers.Primitive;
using Tqc.IR.References;

namespace Tqc.Semantics;

/// <summary>
/// A `?T` is a condition: `if (x)` is true when `x` has a value, `if (!x)` when it has none, and `and`, `or` and `!` take
/// `?T` as well. Where the condition says `x` has a value, `x` (a local or a parameter) is a `T`: it is read as `x.?`, which
/// cannot fail there. That holds inside the `if`, in the right side of `and`/`or`, in the branch of `?:` and in the body of
/// `while`; after an `if` whose other branch leaves (`return`, `throw`, `break` or a call of a `noreturn` function) it holds
/// for the rest of the block. An assignment to the variable (or `&x`, `x++`) ends it.
/// </summary>
internal sealed partial class TypeChecker
{
    /// <summary>The `T` of the `?T` variables (`IrLocal` or `TqParameter`) that have a value where the code being checked runs.</summary>
    private Dictionary<object, ITypeRef> _narrowed = new(ReferenceEqualityComparer.Instance);

    /// <summary>What a condition tells: which variables have a value when it is true and when it is false.</summary>
    private sealed record Flow(Dictionary<object, ITypeRef> WhenTrue, Dictionary<object, ITypeRef> WhenFalse)
    {
        public static Flow None => new(NewSet(), NewSet());
        public Flow Swapped => new(WhenFalse, WhenTrue);
    }

    private static Dictionary<object, ITypeRef> NewSet() => new(ReferenceEqualityComparer.Instance);

    private Dictionary<object, ITypeRef> Snapshot() => new(_narrowed, ReferenceEqualityComparer.Instance);

    private static object? SymbolOf(IrExpression expression) => expression switch
    {
        IrReference { Reference: LocalReference local } => local.Local,
        IrReference { Reference: ParameterReference parameter } => parameter.Parameter,
        IrLocal local => local,
        _ => null,
    };

    private void Kill(IrExpression expression)
    {
        if (SymbolOf(expression) is { } symbol) _narrowed.Remove(symbol);
    }

    private static Dictionary<object, ITypeRef> Union(Dictionary<object, ITypeRef> a, Dictionary<object, ITypeRef> b)
    {
        var result = new Dictionary<object, ITypeRef>(a, ReferenceEqualityComparer.Instance);
        foreach (var (key, value) in b) result[key] = value;
        return result;
    }

    private static Dictionary<object, ITypeRef> Intersect(Dictionary<object, ITypeRef> a, Dictionary<object, ITypeRef> b)
    {
        var result = NewSet();
        foreach (var (key, value) in a)
            if (b.ContainsKey(key)) result[key] = value;
        return result;
    }

    /// <summary>Runs `run` with `facts` known, and forgets them afterwards (what `run` assigned stays forgotten).</summary>
    private T WithNarrowed<T>(Dictionary<object, ITypeRef> facts, Func<T> run)
    {
        List<object> added = [];
        foreach (var (key, value) in facts)
        {
            if (_narrowed.ContainsKey(key)) continue;
            _narrowed[key] = value;
            added.Add(key);
        }

        try { return run(); }
        finally { foreach (var key in added) _narrowed.Remove(key); }
    }

    private void Apply(Dictionary<object, ITypeRef> facts)
    {
        foreach (var (key, value) in facts) _narrowed[key] = value;
    }

    /// <summary>
    /// Runs `run` for code that may run in any order or any number of times (a loop, the arm of a `match`, a `catch`, a `defer`): what it
    /// assigns is not known to have a value before it, and what it learns stays inside it.
    /// </summary>
    private T Isolated<T>(IrNode region, Func<T> run)
    {
        HashSet<object> assigned = new(ReferenceEqualityComparer.Instance);
        CollectAssigned(region, assigned);
        foreach (var symbol in assigned) _narrowed.Remove(symbol);

        var after = Snapshot();
        try { return run(); }
        finally { _narrowed = after; }
    }

    private static void CollectAssigned(IrNode node, HashSet<object> assigned)
    {
        switch (node)
        {
            case IrAssign assign when SymbolOf(assign.Target) is { } target:
                assigned.Add(target);
                break;
            case IrUnary { Operator: UnaryOperator.Increment or UnaryOperator.Decrement } unary when SymbolOf(unary.Operand) is { } operand:
                assigned.Add(operand);
                break;
            case IrAddressOf addressOf when SymbolOf(addressOf.Operand) is { } referenced:
                assigned.Add(referenced);
                break;
        }

        IEnumerable<IrNode> children = node switch
        {
            IrBody body => body.Children,
            IrMatch match => match.Arms.SelectMany(arm => (arm.Conditions ?? arm.Patterns).Append(arm.Body)).Prepend(match.Subject),
            IrSizeChoice choice => choice.Variants.Select(variant => (IrNode)variant.Expression),
            _ => LifetimeChecker.ChildrenOf(node),
        };
        foreach (var child in children) CollectAssigned(child, assigned);
    }

    /// <summary>
    /// A condition: `bool`, or a `?T` (true when it has a value, which is rewritten as `x != null`). Also says what the condition tells about
    /// the variables. The checked expression comes with its type in the table.
    /// </summary>
    private (IrExpression Node, ITypeRef? Type, Flow Flow) VisitCondition(IrExpression condition)
    {
        switch (condition)
        {
            case IrLogical logical:
            {
                var left = VisitCondition(logical.Left);
                // The right side only runs when the left one was true (`and`) or false (`or`).
                var known = logical.IsAnd ? left.Flow.WhenTrue : left.Flow.WhenFalse;
                var right = WithNarrowed(known, () => VisitCondition(logical.Right));

                var (node, type) = CheckLogical(logical, left.Node, right.Node);
                types.Set(node, type!);

                var flow = logical.IsAnd
                    ? new Flow(Union(left.Flow.WhenTrue, right.Flow.WhenTrue), Intersect(left.Flow.WhenFalse, right.Flow.WhenFalse))
                    : new Flow(Intersect(left.Flow.WhenTrue, right.Flow.WhenTrue), Union(left.Flow.WhenFalse, right.Flow.WhenFalse));
                return (node, type, flow);
            }

            case IrUnary { Operator: UnaryOperator.Not, IsPostfix: false } not:
            {
                var operand = VisitCondition(not.Operand);
                var (node, type) = CheckUnary(not, operand.Node);
                if (type != null) types.Set(node, type);
                return (node, type, operand.Flow.Swapped);
            }

            default:
            {
                var value = Visit(condition);
                if (TypeOf(value) is not { } type || !CompilerStd.Types.IsNullable(type, out var inner))
                    return (value, TypeOf(value), Flow.None);

                var @null = new IrNull(value.Location);
                types.Set(@null, new NullTypeRef());
                var test = new IrBinary(value.Location, BinaryOperator.NotEqual, value, @null);
                var bool_ = BoolType();
                types.Set(test, bool_);

                var flow = Flow.None;
                if (SymbolOf(value) is { } symbol && value is IrReference) flow.WhenTrue[symbol] = inner;
                return (test, bool_, flow);
            }
        }
    }

    /// <summary>The condition as the statement or expression that takes it checks it: once for each choice of sizes.</summary>
    private (IrExpression Node, Flow Flow) VisitConditionPerSize(IrExpression condition)
    {
        var flow = Flow.None;
        var node = PerSizeValue(condition.Location, () =>
        {
            var visited = VisitCondition(condition);
            flow = visited.Flow;
            return visited.Node;
        });
        return (node, flow);
    }
}
