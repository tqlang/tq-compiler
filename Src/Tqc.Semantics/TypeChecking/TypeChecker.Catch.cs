using Tqc.IR.Nodes;
using Tqc.IR.ProgramMembers;
using Tqc.IR.ProgramMembers.Primitive;
using Tqc.IR.ProgramMembers.Tq;
using Tqc.IR.References;

namespace Tqc.Semantics;

/// <summary>`value catch(error) { ... }`, and the `break value` that gives its value.</summary>
internal sealed partial class TypeChecker
{
    /// <summary>The value the `catch` around the code being checked wants; `Type` is null when it is not known.</summary>
    /// <param name="Collected">
    /// For a block of an arm of a `match` used as a value, whose type is not known yet: where the types of its `break value`s go
    /// (the type of the `match` is the one they and the other arms have in common).
    /// </param>
    private sealed record CatchContext(ITypeRef? Type, List<ITypeRef?>? Collected = null);

    /// <summary>The arms of the `match` that is a whole statement: nobody keeps its value, so its blocks do not give one.</summary>
    private IrMatchArm[]? _discardedMatch;

    private CatchContext? _catch;

    /// <summary>The block of the `catch` that is a whole statement: nobody keeps its value.</summary>
    private IrBody? _discardedCatch;

    /// <summary>The blocks that are checked already: an expression is checked once for each size of the target, its blocks only once.</summary>
    private readonly HashSet<IrBody> _checkedCatches = new(ReferenceEqualityComparer.Instance);

    /// <summary>`throw value`: the value is an `error`, and the function returns a `!T`.</summary>
    private IrStatement CheckThrow(IrReturnStatement statement)
    {
        var value = Visit(statement.ReturnValue!);
        var checkedStatement = statement with { ReturnValue = value };

        var declared = _function is { ReturnType: { } written } and not (TqConstructor or TqDestructor)
            ? TypeFromExpression(written)
            : null;

        if (_function == null || _function is TqConstructor or TqDestructor || _function.ReturnType == null
            || (declared != null && !CompilerStd.Types.IsFailable(declared, out _)))
            Error("'throw' returns an error from the function, so the function has to return a '!T'", statement.Location);

        if (TypeOf(value) is { } type && !IsError(type))
            Error($"'throw' takes a value that extends 'error', not '{TypeFormatter.Format(type)}'", value.Location);

        return checkedStatement;
    }

    private static bool IsError(ITypeRef type) =>
        type is StructTypeReference { Struct: var structure } && StructSemantics.IsError(structure);

    /// <summary>
    /// The expressions a node is made of, not its statements: with the ones of the arms of a `match` and of the versions of what
    /// depends on the sizes of the target, which are not nodes themselves.
    /// </summary>
    private static IEnumerable<IrNode> ExpressionsOf(IrNode node)
    {
        var children = node switch
        {
            IrMatch match => match.Arms
                .SelectMany(arm => (arm.Conditions ?? arm.Patterns).Append(arm.Body))
                .Prepend(match.Subject),
            IrSizeChoice choice => choice.Variants.Select(variant => (IrNode)variant.Expression),
            _ => LifetimeChecker.ChildrenOf(node),
        };

        return children.Where(child => child is not IrStatement);
    }

    private (IrExpression, ITypeRef?) VisitCatch(IrCatch caught)
    {
        var discarded = ReferenceEquals(caught.Body, _discardedCatch);
        var operand = Visit(caught.Operand);
        var visited = caught with { Operand = operand };

        ITypeRef? value = null;
        if (TypeOf(operand) is { } type)
        {
            if (CompilerStd.Types.IsFailable(type, out var failed) && failed != null)
                value = ConversionRules.IsStruct(failed, CompilerStd.Types.Void) ? failed : StructSemantics.ValueTypeOf(failed);
            else
                Error($"'catch' takes a '!T', not '{TypeFormatter.Format(type)}'", caught.Location);
        }

        if (_function == null) Error("'catch' can only be used inside a function", caught.Location);

        if (caught.Error is { } error)
        {
            var errorType = new StructTypeReference(CompilerStd.Types.Error);
            types.Set(error, errorType);
            ReferenceRecorder.RecordDeclaredType(error.Location, TypeFormatter.Format(errorType));
        }

        // A value that has a destructor is destroyed even when nobody keeps it, so there has to be one.
        if (value != null && Destructors.IsByValue(value) && Destructors.Has(value)) discarded = false;

        if (_silenced == 0 && _checkedCatches.Add(caught.Body)) CheckCatchBlock(caught, value, discarded);

        return (visited, value);
    }

    private void CheckCatchBlock(IrCatch caught, ITypeRef? value, bool discarded)
    {
        // The statements of the block are checked for the sizes of the target by themselves, as those of any block.
        var (outer, abi, captured, inside) = (_catch, conversions.Abi, _captured, _insideCandidate);
        _catch = new CatchContext(value);
        conversions.Abi = _targetAbi;
        _captured = null;
        _insideCandidate = false;

        Isolated(caught.Body, () => { CheckBody(caught.Body); return 0; });

        if (!discarded && value != null && !ConversionRules.IsStruct(value, CompilerStd.Types.Void) && !IsNoReturn(value)
            && CanReachEnd(caught.Body, null))
            Error($"The end of this 'catch' block can be reached without a value of type '{TypeFormatter.Format(value)}': " +
                  "give one with 'break <value>', or leave with 'return' or the 'break' of a loop", caught.Location);

        (_catch, conversions.Abi, _captured, _insideCandidate) = (outer, abi, captured, inside);
    }

    /// <summary>
    /// `defer` and `errdefer`: the statement runs when the block is left, wherever that is, so it cannot `return`, `throw`, `try` or `break` out of itself.
    /// `errdefer` only means something in a function that returns a `!T`.
    /// </summary>
    private IrStatement CheckDefer(IrDefer defer)
    {
        if (_function == null) Error("'defer' can only be used inside a function", defer.Location);

        if (defer.OnlyOnError)
        {
            var returns = _function is { ReturnType: { } returnExpression } and not (TqConstructor or TqDestructor)
                ? TypeFromExpression(returnExpression)
                : null;
            if (returns == null || !CompilerStd.Types.IsFailable(returns, out _))
                Error("'errdefer' runs when the function returns an error, so the function has to return a '!T'", defer.Location);
        }

        if (defer.Error is { } error)
        {
            var errorType = new StructTypeReference(CompilerStd.Types.Error);
            types.Set(error, errorType);
            ReferenceRecorder.RecordDeclaredType(error.Location, TypeFormatter.Format(errorType));
        }

        var (loops, outerCatch, outerDefer) = (_loopDepth, _catch, _insideDefer);
        (_loopDepth, _catch, _insideDefer) = (0, null, true);
        // It runs when the block is left: nothing is known about the variables there.
        var outerNarrowed = _narrowed;
        _narrowed = NewSet();
        var body = (IrStatement)CheckNode(defer.Body);
        _narrowed = outerNarrowed;
        (_loopDepth, _catch, _insideDefer) = (loops, outerCatch, outerDefer);

        return defer with { Body = body };
    }

    private IrStatement CheckCatchValue(IrBreak statement)
    {
        var written = statement.Value!;

        if (_catch == null)
        {
            Error("'break <value>' gives the value of a 'catch' or 'match' block, and this is not inside one", statement.Location);
            return statement with { Value = Visit(written) };
        }

        if (_catch.Type is not { } wanted)
        {
            var visitedValue = Visit(written);
            _catch.Collected?.Add(TypeOf(visitedValue));
            return statement with { Value = visitedValue };
        }

        if (ConversionRules.IsStruct(wanted, CompilerStd.Types.Void))
        {
            Error("This 'catch' is of a '!void', which has no value to give", written.Location);
            return statement with { Value = Visit(written) };
        }

        var value = VisitExpecting(written, Expectation.Of(wanted));
        return statement with { Value = Coerce(value, wanted, TypeExpressionOf(wanted, value.Location), "the value of 'catch'") };
    }
}
