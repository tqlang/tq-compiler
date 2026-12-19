using Tqc.Core;
using Tqc.IR;
using Tqc.IR.Nodes;
using Tqc.IR.ProgramMembers;
using Tqc.IR.ProgramMembers.Primitive;
using Tqc.IR.ProgramMembers.Tq;
using Tqc.IR.References;
using Tqc.Dotnet.ProgramMembers;

namespace Tqc.Semantics;

/// <summary>
/// Infers how each `*T` of a struct by value is kept (see <see cref="PointerSite"/>): `Ref`, a managed pointer, by default, and `Box`, the
/// object that has the struct, where something needs it. What needs a `Box`:
/// - a field (it can be kept, so it cannot be a managed pointer);
/// - a parameter of a function that can be overridden, or is of a protocol: its signature is the one of the others;
/// - what is converted to another pointee (`*Derived` as `*Base`, `*S` as a protocol): the conversion is the cast of the classes;
/// - what flows into a `Box` (an argument to a parameter that is one, an assignment to one, an argument to a function of .NET): it is one too.
/// The last one is repeated until nothing changes, as `@readonly` is.
/// This only tells: the code that is emitted does not use it yet.
/// </summary>
internal static class PointerInference
{
    public static void Run(TqNamespace module, TypeTable types, Action<string, SourceLocation>? report = null)
    {
        var functions = new List<TqFunction>();
        var fields = new List<TqField>();
        Collect(module, functions, fields);

        // The structs that others extend (and the abstract ones): a call through a pointer to one of them goes to the most derived function,
        // which needs the object to know what the struct is. A `ref` would lose it.
        var bases = new HashSet<IStruct>(ReferenceEqualityComparer.Instance);
        CollectBases(module, bases);
        bool Polymorphic(ITypeRef pointee) => pointee is StructTypeReference { Struct: var s } && bases.Contains(s);
        const string polymorphicReason = "the struct is extended: a call through it must reach the most derived function";

        foreach (var field in fields)
        {
            if (field.Type == null || !IsStructPointer(TypeChecker.TypeFromExpression(field.Type), out _)) continue;
            field.Pointer = new PointerSite();
            field.Pointer.MarkBox("a field is kept by the object that has it");
        }

        foreach (var function in functions)
        {
            var overridable = function.CanBeOverridden || function.Owner is { IsInterface: true };
            foreach (var parameter in function.Parameters ?? [])
            {
                if (parameter.Type == null || !IsStructPointer(TypeChecker.TypeFromExpression(parameter.Type), out var parameterPointee)) continue;
                parameter.Pointer = new PointerSite { IsParameter = true };
                if (Polymorphic(parameterPointee)) parameter.Pointer.MarkBox(polymorphicReason);
                if (overridable) parameter.Pointer.MarkBox("a parameter of a function that can be overridden or is of a protocol");
            }

            foreach (var node in IrWalk.Descendants(function.Body!))
            {
                var declared = node is IrLocal local ? local : node is IrAssign { Target: IrLocal assigned } ? assigned : null;
                if (declared == null || types.Get(declared) is not { } type || !IsStructPointer(type, out var localPointee)) continue;
                if (LifetimeChecker.VariableKey(declared) is not { } key || function.PointerLocals.ContainsKey(key)) continue;
                var localSite = function.PointerLocals[key] = new PointerSite();
                if (Polymorphic(localPointee)) localSite.MarkBox(polymorphicReason);
            }
        }

        bool changed;
        do
        {
            changed = false;
            foreach (var function in functions) changed |= Flows(function, types);
            foreach (var function in functions) changed |= Propagate(function);
        } while (changed);

        // A struct that is a local of the function lives in its stack: its address cannot be what the function gives or keeps.
        if (report == null) return;
        foreach (var function in functions)
        foreach (var site in function.PointerLocals.Values)
        {
            if (site.AddressedItem)
            {
                if ((site.EscapeReason ?? (site.IsBox ? site.Reason : null)) is { } why)
                    report($"The address of {site.AddressedVariable} can only be a `ref`: it is not kept as an object ({why})", site.AddressedAt);
            }
            else if (site.AddressedVariable is { } name && site.EscapeReason is { } reason)
                report($"The address of '{name}' outlives the function ('{name}' lives in its stack): {reason}", site.AddressedAt);
        }
    }

    /// <summary>What flows into a pointer that escapes escapes too.</summary>
    private enum FlowKind { Plain, Return, Keep, Local }

    private static bool Propagate(TqFunction function)
    {
        var changed = false;
        var sites = function.PointerLocals.Values.Concat((function.Parameters ?? []).Select(parameter => parameter.Pointer).OfType<PointerSite>());
        foreach (var site in sites)
        foreach (var destination in site.FlowsInto)
        {
            if (destination.KeptReason != null) changed |= site.MarkKept(destination.KeptReason);
            if (destination.ReturnedReason != null && !destination.IsParameter && !site.IsParameter) changed |= site.MarkReturned(destination.ReturnedReason);
        }
        return changed;
    }

    private static bool Flows(TqFunction function, TypeTable types)
    {
        var changed = false;

        PointerSite? SiteOf(IrExpression? expression, out string name)
        {
            name = "";
            switch (expression)
            {
                case IrReference { Reference: ParameterReference parameter }:
                    name = $"parameter '{parameter.Parameter.Name}'";
                    return parameter.Parameter.Pointer;
                case IrReference { Reference: LocalReference } or IrLocal:
                {
                    if (LifetimeChecker.VariableKey(expression!) is not { } key || !function.PointerLocals.TryGetValue(key, out var site)) return null;
                    name = $"local '{(expression is IrLocal l ? l.name : ((LocalReference)((IrReference)expression).Reference).Local.name)}'";
                    return site;
                }
                case IrReference { Reference: FieldReference { Field: TqField field } }:
                    name = $"field '{field.Name}'";
                    return field.Pointer;
                case IrAccess { access.Reference: FieldReference { Field: TqField accessed } }:
                    name = $"field '{accessed.Name}'";
                    return accessed.Pointer;
                default:
                    return null;
            }
        }

        // `&x` of a struct that is a local: the local is what has to be in a `Box` if the pointer is.
        PointerSite? AddressedLocal(IrExpression? expression, out string name)
        {
            name = "";
            if (expression is IrAddressOf { Operand: IrIndex or IrAccess } item)
            {
                if (types.Get(item) is not { } itemType || !IsStructPointer(itemType, out _)) return null;
                var what = item.Operand is IrIndex ? "an item of an array" : "a field";
                name = $"{what} (its address)";
                var itemKey = ("[item]", item.Location);
                if (function.PointerLocals.TryGetValue(itemKey, out var known)) return known;
                return function.PointerLocals[itemKey] = new PointerSite { AddressedVariable = what, AddressedItem = true, AddressedAt = item.Location };
            }

            if (expression is not IrAddressOf { Operand: IrReference { Reference: LocalReference local } operand } address) return null;
            if (types.Get(address) is not { } addressType || !IsStructPointer(addressType, out _)) return null;
            if (LifetimeChecker.VariableKey(operand) is not { } key) return null;

            name = $"local '{local.Local.name}' (its address)";
            if (function.PointerLocals.TryGetValue(key, out var existing)) return existing;
            return function.PointerLocals[key] = new PointerSite { AddressedVariable = local.Local.name, AddressedAt = operand.Location };
        }

        // The uses of a pointer that a `ref` can have: reaching a field or a function through it, and being the argument of a `ref`
        // parameter or the value of a `ref` variable. Any other use (an item of a list, a `?*T`, a return, a generic argument…) needs the object.
        var safe = new HashSet<IrNode>(ReferenceEqualityComparer.Instance);
        var followed = new HashSet<IrNode>(ReferenceEqualityComparer.Instance);

        void Flow(IrExpression? source, PointerSite? destination, string destinationName, ITypeRef? sourceType, ITypeRef? destinationType, FlowKind kind = FlowKind.Plain)
        {
            // A conversion wraps the expression: what is kept is the inner one, as the type that the conversion makes.
            if (source is IrConvert conversion)
            {
                Flow(conversion.Expression, destination, destinationName, types.Get(conversion.Expression), TypeChecker.TypeFromExpression(conversion.toType), kind);
                return;
            }

            var site = SiteOf(source, out var name);
            var addressed = site == null ? AddressedLocal(source, out name) : null;
            var origin = site ?? addressed;
            if (origin == null) return;
            followed.Add(source!);

            var sameKind = destination != null && sourceType != null && destinationType != null
                           && IsStructPointer(sourceType, out var sp) && IsStructPointer(destinationType, out var dp)
                           && TypeFormatter.Format(sp) == TypeFormatter.Format(dp);
            if (sameKind) safe.Add(source!);

            if (sourceType != null && destinationType != null
                && IsStructPointer(sourceType, out var from) && IsStructPointer(destinationType, out var to)
                && TypeFormatter.Format(from) != TypeFormatter.Format(to))
                changed |= origin.MarkBox($"converted from '*{TypeFormatter.Format(from)}' to '*{TypeFormatter.Format(to)}'");

            if (destination != null && destination != origin) origin.FlowsInto.Add(destination);
            if (kind == FlowKind.Return) changed |= origin.MarkReturned("it is returned");
            else if (kind == FlowKind.Keep || (destination == null && kind == FlowKind.Plain))
                changed |= origin.MarkKept(destination == null ? "it is given to something where the compiler cannot follow it" : $"it is kept in {destinationName}");

            if (destination is { IsBox: true }) changed |= origin.MarkBox($"flows into the box of {destinationName}");
            else if (destination == null) changed |= origin.MarkBox("flows into something that is not a `ref`");
        }

        foreach (var node in IrWalk.Descendants(function.Body!))
        {
            switch (node)
            {
                case IrAccess { baseExpr: { } receiver }:
                    safe.Add(receiver);
                    break;
                case IrCall call:
                {
                    var callee = CalleeOf(call);
                    var arguments = call.ArgumentsList.arguments;

                    if (callee is TqFunction tq)
                    {
                        for (var i = 0; i < arguments.Length && i < (tq.Parameters?.Length ?? 0); i++)
                        {
                            var parameter = tq.Parameters![i];
                            Flow(arguments[i], parameter.Pointer, $"parameter '{parameter.Name}' of '{tq.Name}'",
                                types.Get(arguments[i]), parameter.Type != null ? TypeChecker.TypeFromExpression(parameter.Type) : null);
                        }
                    }
                    else if (callee is DotnetMethod dotnet)
                    {
                        foreach (var argument in arguments)
                        {
                            if (types.Get(argument) is not { } type || !IsStructPointer(type, out _)) continue;
                            followed.Add(argument);
                            var site = SiteOf(argument, out _) ?? AddressedLocal(argument, out _);
                            if (site == null) continue;
                            changed |= site.MarkBox($"passed to '{dotnet.Name}', a function of .NET that takes `Ref(T)`");
                            changed |= site.MarkKept($"it is passed to '{dotnet.Name}', a function of .NET that may keep it");
                        }
                    }
                    break;
                }

                case IrAssign assign:
                {
                    safe.Add(assign.Target);
                    var target = SiteOf(assign.Target, out var name);
                    Flow(assign.Source, target, name, types.Get(assign.Source), types.Get(assign.Target), assign.Target is IrLocal or IrReference { Reference: LocalReference or ParameterReference } ? FlowKind.Local : FlowKind.Keep);
                    break;
                }

                case IrReturnStatement { ReturnValue: { } value } when function.ReturnType != null:
                    Flow(value, null, "", types.Get(value), TypeChecker.TypeFromExpression(function.ReturnType), FlowKind.Return);
                    break;
            }
        }

        // The address of a struct that is a local, where the compiler does not follow it (an item of an array literal, a generic argument…).
        foreach (var node in IrWalk.Descendants(function.Body!))
        {
            if (node is not IrAddressOf || followed.Contains(node) || safe.Contains(node)) continue;
            if (AddressedLocal((IrExpression)node, out _) is { } lost)
                changed |= lost.MarkKept("its address is used where the compiler cannot follow it");
        }

        // Everything else that uses a pointer as a value.
        foreach (var node in IrWalk.Descendants(function.Body!))
        {
            if (node is not (IrReference { Reference: ParameterReference or LocalReference or FieldReference } or IrLocal) || safe.Contains(node)) continue;
            if (types.Get(node) is not { } type || !IsStructPointer(type, out _)) continue;
            if (SiteOf((IrExpression)node, out var name) is { } used)
                changed |= used.MarkBox($"{name} is used as a value that is kept as an object");
        }

        return changed;
    }

    private static IFunction? CalleeOf(IrCall call) => call.callee switch
    {
        IrReference { Reference: FunctionTypeReference { Function: var function } } => function,
        IrAccess { access.Reference: FunctionTypeReference { Function: var function } } => function,
        _ => null,
    };

    /// <summary>`*T` where `T` is a struct by value of Tq: the pointers that can be a `ref T`.</summary>
    private static bool IsStructPointer(ITypeRef? type, out ITypeRef pointee)
    {
        pointee = null!;
        if (type == null || !CompilerStd.Types.IsRef(type, out var referred)) return false;
        if (referred is not StructTypeReference { Struct: TqStruct } || !Destructors.IsByValue(referred)) return false;
        pointee = referred;
        return true;
    }

    private static void CollectBases(TqNamespace @namespace, HashSet<IStruct> bases)
    {
        void Visit(IMember member)
        {
            if (member is not TqStruct structure) return;
            if (structure.IsAbstract) bases.Add(structure);
            if (structure.BaseStruct is { } @base) bases.Add(@base);
            foreach (var inner in structure.Members.Values) Visit(inner);
        }

        foreach (var member in @namespace.Members.Values) Visit(member);
        foreach (var child in @namespace.Namespaces.Values) CollectBases(child, bases);
    }

    private static void Collect(TqNamespace @namespace, List<TqFunction> functions, List<TqField> fields)
    {
        foreach (var member in @namespace.Members.Values) CollectFrom(member, functions, fields);
        foreach (var child in @namespace.Namespaces.Values) Collect(child, functions, fields);
    }

    private static void CollectFrom(IMember member, List<TqFunction> functions, List<TqField> fields)
    {
        switch (member)
        {
            case TqStruct structure:
                foreach (var inner in structure.Members.Values) CollectFrom(inner, functions, fields);
                break;
            case TqTypedef typedef:
                foreach (var inner in typedef.Members.Values) CollectFrom(inner, functions, fields);
                break;
            case TqFunctionGroup group:
                foreach (var function in group) if (function.Body != null) functions.Add(function);
                break;
            case TqFunction { Body: not null } function:
                functions.Add(function);
                break;
            case TqField field:
                fields.Add(field);
                break;
            case TqProperty property:
                if (property.GetterFunction is { Body: not null } getter) functions.Add(getter);
                if (property.SetterFunction is { Body: not null } setter) functions.Add(setter);
                break;
        }
    }
}
