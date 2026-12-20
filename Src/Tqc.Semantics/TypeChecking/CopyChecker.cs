using Tqc.Core;
using Tqc.IR.Nodes;
using Tqc.IR.References;

namespace Tqc.Semantics;

/// <summary>
/// A value whose type has a destructor cannot be copied: the copy would have the same resource, and only one of them is destroyed. What a
/// function may do with such a value is to use it by name (`let h = g` makes `h` another name for `g`), pass it to a call (the callee does
/// not own it), give a new one (`new T()`, the result of a call) and return a variable it owns (the value goes to the caller). Everything
/// that would keep the value in another place is a copy, and is reported: `a = b`, `this.f = b`, `array[i] = b`, `[b]`, and a `return`
/// of something the function does not own (a parameter, a field, an element, another name of a value).
/// </summary>
internal sealed class CopyChecker(Action<string, SourceLocation> report, Func<IrExpression, ITypeRef?> typeOf)
{
    /// <summary>The locals that are another name for a value: `let h = g`.</summary>
    private readonly HashSet<object> _aliases = [];

    public void Check(IrNode body) => Visit(body);

    private void Visit(IrNode node)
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
                Report(assign.Source, "kept in another place");
                break;

            case IrReturnStatement { Throws: false, ReturnValue: { } value } when HasDestructor(value) && IsPlace(value) && !IsOwnedLocal(value):
                Report(value, "returned");
                break;

            case IrArray array:
                foreach (var element in array.Elements)
                    if (HasDestructor(element) && IsPlace(element)) Report(element, "put in an array");
                break;
        }

        if (node is IrBody body)
            foreach (var child in body.Children) Visit(child);
        else
            foreach (var child in LifetimeChecker.ChildrenOf(node)) Visit(child);
    }

    private void Report(IrExpression value, string what) =>
        report($"The type of {Describe(value)} has a destructor, so the value cannot be copied: it would be {what} and destroyed twice. " +
               "Use it by its name (`let other = value` is another name for it), or give a new value", value.Location);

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

    /// <summary>A local that the function owns: not a parameter, not another name of a value.</summary>
    private bool IsOwnedLocal(IrExpression expression) =>
        expression is IrReference { Reference: LocalReference } && LifetimeChecker.VariableKey(expression) is { } key && !_aliases.Contains(key);

    private bool HasDestructor(IrExpression expression) => typeOf(expression) is { } type && HasDestructor(type);

    private static bool HasDestructor(ITypeRef type) => type switch
    {
        ArrayTypeRef array => HasDestructor(array.Element),
        _ => Destructors.IsByValue(type) && Destructors.Has(type),
    };
}
