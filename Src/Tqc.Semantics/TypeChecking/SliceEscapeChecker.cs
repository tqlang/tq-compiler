using Tqc.Core;
using Tqc.IR.Nodes;
using Tqc.IR.References;

namespace Tqc.Semantics;

/// <summary>
/// An array `[N]T` of a function (a local or a parameter by value) is memory of that function: it is gone when the function returns. A slice
/// made from it (`a[1..3]`, `a` where a `[]T` is expected, `&amp;a`) points into that memory, so it cannot be returned, nor kept in a field,
/// a global or an element: it would be a pointer to memory that is not there. The slice may go on in locals and be passed to a call, and a
/// call that has such a slice as an argument gives a slice that has it too (it may be what the call returned).
/// </summary>
/// <remarks>A callee that keeps its parameter is not followed: the memory it keeps is the caller's.</remarks>
internal sealed class SliceEscapeChecker(Action<string, SourceLocation> report, Func<IrExpression, ITypeRef?> typeOf)
{
    /// <summary>For each local that holds a slice of an array of the function, the name of the array.</summary>
    private readonly Dictionary<object, string> _holders = [];

    public void Check(IrNode body) => Visit(body);

    private void Visit(IrNode node)
    {
        if (node is IrBody body)
            foreach (var child in body.Children) Visit(child);
        else
            foreach (var child in LifetimeChecker.ChildrenOf(node)) Visit(child);

        switch (node)
        {
            case IrReturnStatement { Throws: false, ReturnValue: { } value } when SliceOf(value) is { } array:
                report($"This slice points into '{array}', which is memory of this function and is gone when it returns: return a copy, or fill an array that the caller gives", value.Location);
                break;

            case IrAssign { Target: IrLocal or IrReference { Reference: LocalReference } } assign:
            {
                var key = LifetimeChecker.VariableKey(assign.Target);
                if (key == null) break;

                if (SliceOf(assign.Source) is { } array) _holders[key] = array;
                else _holders.Remove(key);
                break;
            }

            // Kept where the function does not own it: a field, a global, an element, the other side of a pointer.
            case IrAssign assign when SliceOf(assign.Source) is { } array && !IsVariable(assign.Target):
                report($"This slice points into '{array}', which is memory of this function and is gone when it returns: it cannot be kept in '{Describe(assign.Target)}'", assign.Source.Location);
                break;
        }
    }

    private static bool IsVariable(IrExpression target) => target is IrLocal or IrReference { Reference: LocalReference or ParameterReference };

    private static string Describe(IrExpression target) => target switch
    {
        IrAccess => "a field",
        IrIndex => "an element",
        IrReference => "a global or a field",
        _ => "another place",
    };

    /// <summary>The name of the array of the function that the slice this expression has points into, or null.</summary>
    private string? SliceOf(IrExpression expression)
    {
        switch (expression)
        {
            case IrReference { Reference: LocalReference or ParameterReference } when LifetimeChecker.VariableKey(expression) is { } key
                                                                                    && _holders.TryGetValue(key, out var held):
                return held;

            // `a[1..3]` and `a[..]`: a slice of an array, or of a slice.
            case IrIndex index when typeOf(index) is SliceTypeRef:
                return typeOf(index.Target) is ArrayTypeRef ? ArrayOf(index.Target) : SliceOf(index.Target);

            // `&a`, whatever it is converted to.
            case IrAddressOf { Operand: var operand } when typeOf(operand) is ArrayTypeRef:
                return ArrayOf(operand);

            case IrConvert convert when typeOf(convert) is SliceTypeRef:
                return typeOf(convert.Expression) is ArrayTypeRef ? ArrayOf(convert.Expression) : SliceOf(convert.Expression);

            case IrConvert convert:
                return SliceOf(convert.Expression);

            case IrCall call when typeOf(call) is SliceTypeRef:
                foreach (var argument in call.ArgumentsList.arguments)
                    if (SliceOf(argument) is { } array) return array;
                return null;

            default:
                return null;
        }
    }

    /// <summary>The name of an array that is memory of the function: a local, a parameter by value, an element of one.</summary>
    private static string? ArrayOf(IrExpression expression) => expression switch
    {
        IrReference { Reference: LocalReference local } => local.Local.name,
        IrReference { Reference: ParameterReference parameter } => parameter.Parameter.Name,
        IrIndex { Indices.Length: 1 } element => ArrayOf(element.Target),
        _ => null,
    };
}
