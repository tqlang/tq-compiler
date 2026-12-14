using Tqc.IR.Nodes;
using Tqc.Dotnet.ProgramMembers;
using Tqc.IR.ProgramMembers;
using Tqc.IR.ProgramMembers.Primitive;
using Tqc.IR.ProgramMembers.Tq;
using Tqc.IR.References;

namespace Tqc.Semantics;

/// <summary>
/// A `?T` is a condition: `if (x)` is true when `x` has a value, `if (!x)` when it has none, and `and`, `or` and `!` take
/// `?T` as well. Where the condition says `x` has a value, `x` (a local or a parameter) is a `T`: it is read as `x.?`, which
/// cannot fail there. That holds inside the `if`, in the right side of `and`/`or`, in the branch of `?:` and in the body of
/// `while`; after an `if` whose other branch leaves (`return`, `throw`, `break` or a call of a `noreturn` function) it holds
/// for the rest of the block. An assignment to the variable (or `&x`, `x++`) ends it.
///
/// It holds for a path of fields too (`manifest.project`, `a.b.c`) when every step is a struct held by value and the root is a local or a
/// parameter: nothing else has a name for that storage, so only the code that is seen can change it. It ends with an assignment to the path or to
/// a part of it (`manifest = ..`, `manifest.project = ..`), with a call that may change it (a method that is not `@readonly`, called on the
/// path or on a part of it) and for good if the address of the root is taken anywhere in the function.
/// </summary>
internal sealed partial class TypeChecker
{
    /// <summary>The `T` of the `?T` places (a variable, or a path of fields of one) that have a value where the code being checked runs.</summary>
    private Dictionary<NarrowKey, ITypeRef> _narrowed = new();

    /// <summary>The variables (locals and parameters) whose address is taken in the function: something may change them where it is not seen.</summary>
    private HashSet<object> _addressTaken = new(ReferenceEqualityComparer.Instance);

    /// <summary>A place: a variable (`IrLocal` or `TqParameter`) and the names of the fields from it, all of them by value.</summary>
    private sealed class NarrowKey(object root, string[] fields) : IEquatable<NarrowKey>
    {
        public object Root => root;
        public string[] Fields => fields;

        public NarrowKey Then(string field) => new(root, [..fields, field]);

        /// <summary>This place is `other` or a part of it.</summary>
        public bool IsWithin(NarrowKey other) =>
            ReferenceEquals(root, other.Root) && fields.Length >= other.Fields.Length && fields.Take(other.Fields.Length).SequenceEqual(other.Fields);

        public bool Equals(NarrowKey? other) => other != null && ReferenceEquals(root, other.Root) && fields.AsSpan().SequenceEqual(other.Fields);
        public override bool Equals(object? obj) => Equals(obj as NarrowKey);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(root));
            foreach (var field in fields) hash.Add(field);
            return hash.ToHashCode();
        }
    }

    /// <summary>What a condition tells: which places have a value when it is true and when it is false.</summary>
    private sealed record Flow(Dictionary<NarrowKey, ITypeRef> WhenTrue, Dictionary<NarrowKey, ITypeRef> WhenFalse)
    {
        public static Flow None => new(NewSet(), NewSet());
        public Flow Swapped => new(WhenFalse, WhenTrue);
    }

    private static Dictionary<NarrowKey, ITypeRef> NewSet() => new();

    private Dictionary<NarrowKey, ITypeRef> Snapshot() => new(_narrowed);

    private static object? SymbolOf(IrExpression expression) => expression switch
    {
        IrReference { Reference: LocalReference local } => local.Local,
        IrReference { Reference: ParameterReference parameter } => parameter.Parameter,
        IrLocal local => local,
        _ => null,
    };

    private static string? NameOf(IrReference reference) => reference.Reference switch
    {
        UnsolvedRef unsolved => unsolved.Value,
        FieldReference field => field.Field.Name,
        PropertyReference property => property.Property.Name,
        FunctionTypeReference function => function.Function.Name,
        _ => null,
    };

    /// <summary>
    /// The place that a checked expression is, if it can be narrowed: a variable, or fields of one where each step is a struct held by value
    /// (a pointer, a reference or a class in the way means that something else may reach the storage). `.?` is not a step.
    /// </summary>
    private NarrowKey? KeyOf(IrExpression expression)
    {
        switch (expression)
        {
            case IrUnary { Operator: UnaryOperator.Unwrap } unwrap:
                return KeyOf(unwrap.Operand);

            case IrAccess { access.Reference: FieldReference { Field: TqField field } } access when !IsStatic(field):
            {
                if (KeyOf(access.baseExpr) is not { } holder || !HoldsFieldsByValue(TypeOf(access.baseExpr))) return null;
                return holder.Then(field.Name);
            }

            default:
                return SymbolOf(expression) is { } symbol && !_addressTaken.Contains(symbol) ? new NarrowKey(symbol, []) : null;
        }
    }

    /// <summary>The same for an expression that is not checked: by the names, so it says more than it is (what is written there is not known).</summary>
    private static NarrowKey? SyntaxKeyOf(IrExpression expression) => expression switch
    {
        IrUnary { Operator: UnaryOperator.Unwrap } unwrap => SyntaxKeyOf(unwrap.Operand),
        IrAccess { access: var member } access when NameOf(member) is { } name => SyntaxKeyOf(access.baseExpr)?.Then(name),
        IrSizeChoice choice => SyntaxKeyOf(choice.Variants[0].Expression),
        _ => SymbolOf(expression) is { } symbol ? new NarrowKey(symbol, []) : null,
    };

    /// <summary>Whether the fields of a value of this type are part of the storage of the value, not somewhere else that it points to.</summary>
    private static bool HoldsFieldsByValue(ITypeRef? type)
    {
        if (type == null || type is SliceTypeRef) return false;
        if (CompilerStd.Types.IsNullable(type, out var inner)) type = inner;
        return Destructors.IsByValue(type);
    }

    private static bool IsStatic(TqField field) =>
        field.Attributes.OfType<TqBuiltinAttribute>().Any(attribute => attribute.Kind == BuiltinAttribute.Static);

    /// <summary>Nothing is known any more about the place and what is inside it.</summary>
    private void KillWithin(NarrowKey place)
    {
        foreach (var key in _narrowed.Keys.Where(key => key.IsWithin(place)).ToList()) _narrowed.Remove(key);
    }

    /// <summary>Something is written to, or may change, what the expression (not checked yet) is.</summary>
    private void Kill(IrExpression expression)
    {
        if (SyntaxKeyOf(expression) is { } place) KillWithin(place);
    }

    /// <summary>
    /// After a call: a method that is not `@readonly`, called on a place held by value, may have changed it, and what is inside it. A call on
    /// something that is not a place (a class, a pointer) cannot change a place that is held by value.
    /// </summary>
    private void KillAfterCall(IrExpression call)
    {
        if (call is not IrCall { callee: IrAccess { access.Reference: FunctionTypeReference { Function: var function }, baseExpr: var receiver } }) return;
        if (IsFreeFunction(function) || IsKnownReadOnly(function)) return;
        if (KeyOf(receiver) is { } place) KillWithin(place);
    }

    private static bool IsFreeFunction(IFunction function) => function switch
    {
        TqFunction tq => tq.Owner == null || tq.IsStatic,
        IMethod method => method.IsStatic,
        _ => true,
    };

    /// <summary>Whether a call of the function leaves its receiver as it is. A function of the module being checked is evaluated now: see TypeChecker.ReadOnly.cs.</summary>
    private bool IsKnownReadOnly(IFunction function) => function switch
    {
        TqFunction tq when _sites.ContainsKey(tq) => EnsureReadOnly(tq),
        TqFunction tq => tq.VirtualAttributes.IsReadOnly,
        _ => ReadOnlyInference.IsReadOnlyOutsideModule(function),
    };

    /// <summary>The variables of which the code of the function takes the address.</summary>
    private static HashSet<object> AddressesTaken(IrNode? body)
    {
        HashSet<object> taken = new(ReferenceEqualityComparer.Instance);
        if (body == null) return taken;

        foreach (var node in IrWalk.Descendants(body))
            if (node is IrAddressOf addressOf && SyntaxKeyOf(addressOf.Operand) is { } place)
                taken.Add(place.Root);
        return taken;
    }

    private static Dictionary<NarrowKey, ITypeRef> Union(Dictionary<NarrowKey, ITypeRef> a, Dictionary<NarrowKey, ITypeRef> b)
    {
        var result = new Dictionary<NarrowKey, ITypeRef>(a);
        foreach (var (key, value) in b) result[key] = value;
        return result;
    }

    private static Dictionary<NarrowKey, ITypeRef> Intersect(Dictionary<NarrowKey, ITypeRef> a, Dictionary<NarrowKey, ITypeRef> b)
    {
        var result = NewSet();
        foreach (var (key, value) in a)
            if (b.ContainsKey(key)) result[key] = value;
        return result;
    }

    /// <summary>Runs `run` with `facts` known, and forgets them afterwards (what `run` assigned stays forgotten).</summary>
    private T WithNarrowed<T>(Dictionary<NarrowKey, ITypeRef> facts, Func<T> run)
    {
        List<NarrowKey> added = [];
        foreach (var (key, value) in facts)
        {
            if (_narrowed.ContainsKey(key)) continue;
            _narrowed[key] = value;
            added.Add(key);
        }

        try { return run(); }
        finally { foreach (var key in added) _narrowed.Remove(key); }
    }

    private void Apply(Dictionary<NarrowKey, ITypeRef> facts)
    {
        foreach (var (key, value) in facts) _narrowed[key] = value;
    }

    /// <summary>
    /// Runs `run` for code that may run in any order or any number of times (a loop, the arm of a `match`, a `catch`, a `defer`): what it
    /// assigns is not known to have a value before it, and what it learns stays inside it.
    /// </summary>
    private T Isolated<T>(IrNode region, Func<T> run)
    {
        List<NarrowKey> written = [];
        CollectWritten(region, written);
        foreach (var place in written) KillWithin(place);

        var after = Snapshot();
        try { return run(); }
        finally { _narrowed = after; }
    }

    /// <summary>
    /// What the code may write to, as places (by the names, before it is checked): the target of an assignment and what it is a part of (it may be
    /// a property, and its setter changes the whole), what a method may change when it is called on a place, and what `++`, `--` and `&` reach.
    /// </summary>
    private static void CollectWritten(IrNode node, List<NarrowKey> written)
    {
        foreach (var inner in IrWalk.Descendants(node))
        {
            switch (inner)
            {
                case IrAssign assign when SyntaxKeyOf(assign.Target) is { } target:
                    written.Add(target.Fields.Length == 0 ? target : new NarrowKey(target.Root, target.Fields[..^1]));
                    break;
                case IrUnary { Operator: UnaryOperator.Increment or UnaryOperator.Decrement } unary when SyntaxKeyOf(unary.Operand) is { } operand:
                    written.Add(operand.Fields.Length == 0 ? operand : new NarrowKey(operand.Root, operand.Fields[..^1]));
                    break;
                case IrAddressOf addressOf when SyntaxKeyOf(addressOf.Operand) is { } referenced:
                    written.Add(new NarrowKey(referenced.Root, []));
                    break;
                case IrCall { callee: IrAccess { baseExpr: var receiver } } when SyntaxKeyOf(receiver) is { } place:
                    written.Add(place);
                    break;
            }
        }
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

            // `x != null` and `x == null` (and `null != x`, `null == x`) say the same as `x` and `!x`.
            case IrBinary { Operator: BinaryOperator.Equal or BinaryOperator.NotEqual } comparison
                when comparison.Left is IrNull != comparison.Right is IrNull:
            {
                var node = Visit(comparison);
                var flow = Flow.None;
                var operand = (node as IrBinary) is { } checkedComparison
                    ? (checkedComparison.Left is IrNull ? checkedComparison.Right : checkedComparison.Left)
                    : null;

                if (operand != null && TypeOf(operand) is { } operandType && CompilerStd.Types.IsNullable(operandType, out var present)
                    && KeyOf(operand) is { } place)
                {
                    if (comparison.Operator == BinaryOperator.NotEqual) flow.WhenTrue[place] = present;
                    else flow.WhenFalse[place] = present;
                }

                return (node, TypeOf(node), flow);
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
                if (KeyOf(value) is { } place) flow.WhenTrue[place] = inner;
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
