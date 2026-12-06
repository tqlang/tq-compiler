using Tqc.Core;
using Tqc.IR.Nodes;
using Tqc.IR.ProgramMembers;
using Tqc.IR.ProgramMembers.Primitive;
using Tqc.IR.ProgramMembers.Tq;
using Tqc.IR.References;

namespace Tqc.Semantics;

/// <summary>
/// Infers `@readonly` (a virtual attribute) for the methods of a module: the ones that do not write to `this`. A method writes to `this`
/// when a place that starts at `this` (`x`, `this.x`, `this.a.b`, `this.items[i]`) is assigned, changed with `++`/`--`, deleted or has its address taken,
/// or when it calls on such a place a method that is not `@readonly`. What a call of a .NET method does is not known, so it counts as a write.
///
/// A method calls others and may call itself, so it starts out `@readonly` and loses it, until nothing changes.
/// </summary>
internal static class ReadOnlyInference
{
    /// <summary>`roots` are the module and what it depends on; `module` is the one whose methods are inferred.</summary>
    public static void Run(IEnumerable<INamespace> roots, TqNamespace module)
    {
        var globals = new HashSet<IField>();
        foreach (var root in roots) CollectGlobals(root, globals);

        var methods = new List<TqFunction>();
        CollectMethods(module, methods);

        foreach (var method in methods) method.VirtualAttributes.Set(VirtualAttribute.ReadOnly, "does not write to 'this'");

        bool changed;
        do
        {
            changed = false;
            foreach (var method in methods.Where(method => method.VirtualAttributes.IsReadOnly))
            {
                if (FirstWrite(method, globals) is not { } reason) continue;
                method.VirtualAttributes.Remove(VirtualAttribute.ReadOnly);
                method.VirtualAttributes.Set(VirtualAttribute.Mutates, reason);
                changed = true;
            }
        } while (changed);
    }

    private static void CollectGlobals(INamespace @namespace, HashSet<IField> globals)
    {
        if (@namespace is not TqNamespace tq) return;

        foreach (var member in tq.Members.Values.OfType<IField>()) globals.Add(member);
        foreach (var child in tq.Namespaces.Values) CollectGlobals(child, globals);
    }

    private static void CollectMethods(TqNamespace @namespace, List<TqFunction> methods)
    {
        foreach (var member in @namespace.Members.Values) CollectFrom(member, methods);
        foreach (var child in @namespace.Namespaces.Values) CollectMethods(child, methods);
    }

    private static void CollectFrom(IMember member, List<TqFunction> methods)
    {
        switch (member)
        {
            case TqStruct structure:
                foreach (var inner in structure.Members.Values) CollectFrom(inner, methods);
                break;
            case TqTypedef typedef:
                foreach (var inner in typedef.Members.Values) CollectFrom(inner, methods);
                break;
            case TqFunctionGroup group:
                foreach (var function in group) Add(function, methods);
                break;
            case TqFunction function:
                Add(function, methods);
                break;
            case TqProperty property:
                if (property.GetterFunction != null) Add(property.GetterFunction, methods);
                if (property.SetterFunction != null) Add(property.SetterFunction, methods);
                break;
        }
    }

    private static void Add(TqFunction function, List<TqFunction> methods)
    {
        if (function.Owner != null && !function.IsStatic && !function.IsConstructor && function.Body != null && function is not TqDestructor)
            methods.Add(function);
    }

    /// <summary>What in the body writes to `this`, as a short text; null if nothing does.</summary>
    private static string? FirstWrite(TqFunction method, HashSet<IField> globals)
    {
        bool StartsAtThis(IrExpression? expression) => expression switch
        {
            IrReference { Reference: ThisReference } => true,
            // A field named without a receiver is a field of `this`, unless it is a global or a static one.
            IrReference { Reference: FieldReference { Field: { } field } } => !globals.Contains(field) && !IsStatic(field),
            IrAccess { baseExpr: var receiver, access.Reference: FieldReference or PropertyReference } => StartsAtThis(receiver),
            IrIndex index => StartsAtThis(index.Target),
            IrUnary { Operator: UnaryOperator.Unwrap } unwrap => StartsAtThis(unwrap.Operand),
            IrSizeChoice choice => StartsAtThis(choice.Variants[0].Expression),
            _ => false,
        };

        foreach (var node in IrWalk.Descendants(method.Body!))
        {
            switch (node)
            {
                case IrAssign assign when StartsAtThis(assign.Target):
                    return $"assigns to '{Describe(assign.Target)}'";
                case IrUnary { Operator: UnaryOperator.Increment or UnaryOperator.Decrement } unary when StartsAtThis(unary.Operand):
                    return $"changes '{Describe(unary.Operand)}'";
                case IrAddressOf addressOf when StartsAtThis(addressOf.Operand):
                    return $"takes the address of '{Describe(addressOf.Operand)}'";
                case IrDelete delete when StartsAtThis(delete.Operand):
                    return $"destroys '{Describe(delete.Operand)}'";

                case IrCall call:
                {
                    var (function, receiver) = call.callee switch
                    {
                        IrReference { Reference: FunctionTypeReference reference } => (reference.Function, null),
                        IrAccess { access.Reference: FunctionTypeReference reference, baseExpr: var baseExpr } => (reference.Function, baseExpr),
                        _ => (null, null),
                    };
                    if (function == null || IsFreeFunction(function)) break;

                    // A method called by its name alone runs on `this`.
                    var onThis = call.callee is IrReference ? !IsFreeFunction(function) : StartsAtThis(receiver);
                    if (!onThis || IsReadOnly(function)) break;

                    return $"calls '{function.Name}', which is not @readonly";
                }
            }
        }

        return null;
    }

    private static bool IsStatic(IField field) =>
        field is TqField tq && tq.Attributes.OfType<TqBuiltinAttribute>().Any(attribute => attribute.Kind == BuiltinAttribute.Static);

    /// <summary>A function that has no `this`: static, or one of a namespace.</summary>
    private static bool IsFreeFunction(IFunction function) => function switch
    {
        TqFunction tq => tq.Owner == null || tq.IsStatic,
        IMethod method => method.IsStatic,
        _ => true,
    };

    private static bool IsReadOnly(IFunction function) => function switch
    {
        TqFunction tq => tq.VirtualAttributes.IsReadOnly,
        // `unwrap`, `value`, `min` and the like only read.
        IntrinsicMethod => true,
        _ => false,
    };

    private static string Describe(IrExpression expression) => expression switch
    {
        IrReference { Reference: ThisReference } => "this",
        IrReference { Reference: FieldReference field } => field.Field.Name,
        IrAccess { baseExpr: var receiver, access.Reference: var member } => $"{Describe(receiver)}.{member}",
        IrIndex index => $"{Describe(index.Target)}[..]",
        IrUnary unary => Describe(unary.Operand),
        _ => "..",
    };
}
