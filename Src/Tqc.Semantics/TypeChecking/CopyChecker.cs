using Tqc.Core;
using Tqc.IR.Nodes;
using Tqc.IR.ProgramMembers.Tq;
using Tqc.IR.References;

namespace Tqc.Semantics;

/// <summary>
/// A value whose type has a destructor has one owner: copying it would give two owners of the same resource, and each would destroy it.
/// What a function may do with one:
/// <list type="bullet">
/// <item>use it by name (`let h = g` makes `h` another name for `g`), pass it to a call (the callee does not own it) and read it;</item>
/// <item>give it a new value (`new T()`, a call);</item>
/// <item><b>move</b> a variable it owns to another place (`a = b`, `this.f = b`, `array[i] = b`, `[b]`) or return it: the owner is the new place,
/// and the variable is dead from then on, as after `destroy` but without the destructor. The checker adds that as `IrDelete { Moved: true }`
/// after the statement, so the lifetime checker and the backends handle it as they do a `destroy`.</item>
/// </list>
/// What is not owned by the function (a parameter, a field, an element, another name of a value) cannot be moved: the one that owns it would
/// destroy it too.
/// </summary>
internal sealed class CopyChecker(Action<string, SourceLocation> report, Func<IrExpression, ITypeRef?> typeOf, Action<IrExpression, ITypeRef> setType)
{
    /// <summary>The locals that are another name for a value: `let h = g`.</summary>
    private readonly HashSet<object> _aliases = [];

    public void Check(IrBody body) => VisitBody(body);

    private void VisitBody(IrBody body)
    {
        for (var i = 0; i < body.Children.Count; i++)
        {
            var moved = new List<IrExpression>();
            if (body.Children[i] is IrBody block) VisitBody(block);
            else VisitStatement(body.Children[i], moved);
            body.Children[i] = WithClones(body.Children[i]);

            // The variable that was moved is dead after the statement.
            foreach (var source in moved.DistinctBy(source => LifetimeChecker.VariableKey(source)))
                body.Children.Insert(++i, new IrDelete(source.Location, source, Moved: true));
        }
    }

    /// <summary>`moved` gets the variables that the expressions of this statement move; the nested statements have their own.</summary>
    private void VisitStatement(IrNode node, List<IrExpression> moved)
    {
        switch (node)
        {
            // `let h = g`: another name, not a copy.
            case IrAssign { Target: IrLocal local, Source: var source }:
                if (LifetimeChecker.VariableKey(local) is { } key)
                {
                    if (HasDestructor(source) && IsPlace(source)) _aliases.Add(key);
                    else _aliases.Remove(key);
                }
                break;

            // `a = a` does nothing.
            case IrAssign assign when HasDestructor(assign.Source) && IsPlace(assign.Source)
                                      && !(LifetimeChecker.VariableKey(assign.Target) is { } target && target.Equals(LifetimeChecker.VariableKey(assign.Source))):
                Move(assign.Source, moved);
                break;

            // What `return` gives is the owner's to give: the function does not destroy it.
            case IrReturnStatement { Throws: false, ReturnValue: { } value } when HasDestructor(value) && IsPlace(value) && !IsOwnedLocal(value):
                Report(value);
                break;

            // A parameter that is consumed takes the value: what is given must be moved (or be new), the function that gives it keeps nothing.
            case IrCall call:
                Consume(ParametersOf(call), call.ArgumentsList.arguments, moved);
                break;

            case IrNew { Constructor: TqFunction constructor } created:
                Consume(constructor.Parameters, created.ArgumentsList.arguments, moved);
                break;

            case IrArray array:
                foreach (var element in array.Elements)
                    if (HasDestructor(element) && IsPlace(element)) Move(element, moved);
                break;
        }

        foreach (var child in node is IrBody body ? body.Children : LifetimeChecker.ChildrenOf(node))
        {
            switch (child)
            {
                case IrBody nested:
                    VisitBody(nested);
                    break;

                // A branch or the body of a loop that is not a block: there is nowhere to put what a move leaves after it.
                case IrStatement nestedStatement when node is not IrBody and not IrExpressionStatement:
                {
                    var inner = new List<IrExpression>();
                    VisitStatement(nestedStatement, inner);
                    if (inner.Count > 0) report("A value that is moved here must be in a block ({ }), so the variable is marked as moved after it", inner[0].Location);
                    break;
                }

                default:
                    VisitStatement(child, moved);
                    break;
            }
        }
    }

    internal static TqParameter[]? ParametersOf(IrCall call) => call.callee switch
    {
        IrReference { Reference: FunctionTypeReference { Function: TqFunction function } } => function.Parameters,
        IrAccess { access.Reference: FunctionTypeReference { Function: TqFunction function } } => function.Parameters,
        _ => null,
    };

    private void Consume(TqParameter[]? parameters, IrExpression[] arguments, List<IrExpression> moved)
    {
        for (var i = 0; i < arguments.Length && i < (parameters?.Length ?? 0); i++)
            if (parameters![i].Consume && HasDestructor(arguments[i]) && IsPlace(arguments[i]))
                Move(arguments[i], moved);
    }

    /// <summary>
    /// `a = b` and `return b` copy a value: a struct that says `implements Cloneable` is copied with the `clone` it writes, so that is what is called.
    /// A struct that says nothing is copied as it is, and the backend does that by itself (one that needs more, as Rust, asks for the call).
    /// </summary>
    private IrNode WithClones(IrNode statement) => WithClones2(statement);
    private IrNode WithClones2(IrNode statement) => statement switch
    {
        IrExpressionStatement { Expression: IrAssign } wrapper => wrapper with { Expression = (IrExpression)WithClones(wrapper.Expression) },
        IrAssign assign when CloneOf(assign.Source) is { } call => assign with { Source = call },
        IrReturnStatement { Throws: false, ReturnValue: { } value } @return when !IsOwnedLocal(value) && CloneOf(value) is { } call => @return with { ReturnValue = call },
        _ => statement,
    };

    private IrExpression? CloneOf(IrExpression source)
    {
        if (!IsPlace(source) || typeOf(source) is not StructTypeReference { Struct: TqStruct { DeclaresCloneable: true } structure } type) return null;
        var clone = structure.Members.GetValueOrDefault("clone") switch
        {
            TqFunctionGroup group => group.Functions.FirstOrDefault(),
            TqFunction function => function,
            _ => null,
        };
        if (clone == null) return null;

        var location = source.Location;
        var call = new IrCall(location, new IrAccess(location, source, new IrReference(location, new FunctionTypeReference(clone))), new IrArgumentsList(location, []));
        setType(call, type);
        return call;
    }

    private void Move(IrExpression source, List<IrExpression> moved)
    {
        if (IsOwnedLocal(source)) moved.Add(source);
        else Report(source);
    }

    private void Report(IrExpression value) =>
        report($"The type of {Describe(value)} has a destructor, and {Whose(value)}: it would be destroyed twice. " +
               "Use it by its name (`let other = value` is another name for it), or give a new value", value.Location);

    private static string Whose(IrExpression value) => value switch
    {
        IrReference { Reference: ParameterReference } => "the function does not own it, so it cannot be kept or returned",
        IrReference { Reference: LocalReference } => "it is another name for a value of somewhere else",
        _ => "something else owns it, so it cannot be kept or returned",
    };

    private static string Describe(IrExpression value) => value switch
    {
        IrReference { Reference: LocalReference local } => $"'{local.Local.name}'",
        IrReference { Reference: ParameterReference parameter } => $"'{parameter.Parameter.Name}'",
        IrReference { Reference: FieldReference field } => $"the field '{field.Field.Name}'",
        IrAccess { access.Reference: FieldReference field } => $"the field '{field.Field.Name}'",
        IrIndex => "this element",
        _ => "this value",
    };

    /// <summary>A thing that has its own place: a variable, a field, an element (what `new` and a call give is not).</summary>
    private static bool IsPlace(IrExpression expression) => expression is IrReference { Reference: LocalReference or ParameterReference or FieldReference } or IrAccess { access.Reference: FieldReference } or IrIndex;

    /// <summary>A variable that the function owns: a local that is not another name of a value, or a parameter that is consumed.</summary>
    private bool IsOwnedLocal(IrExpression expression) =>
        expression is IrReference { Reference: ParameterReference { Parameter.Consume: true } }
        || expression is IrReference { Reference: LocalReference } && LifetimeChecker.VariableKey(expression) is { } key && !_aliases.Contains(key);

    private bool HasDestructor(IrExpression expression) => typeOf(expression) is { } type && HasDestructor(type);

    private static bool HasDestructor(ITypeRef type) => type switch
    {
        ArrayTypeRef array => HasDestructor(array.Element),
        _ => Destructors.IsByValue(type) && Destructors.Has(type),
    };
}
