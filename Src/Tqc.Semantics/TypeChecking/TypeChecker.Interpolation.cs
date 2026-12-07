using Tqc.Core;
using Tqc.IR.Nodes;
using Tqc.IR.ProgramMembers;
using Tqc.IR.ProgramMembers.Primitive;
using Tqc.IR.ProgramMembers.Tq;
using Tqc.IR.References;

namespace Tqc.Semantics;

internal sealed partial class TypeChecker
{
    /// <summary>The call whose arguments are being converted: the function chosen, the value it is called on, and the arguments.</summary>
    private sealed record CallSite(IFunction Function, IrExpression? Receiver, IrExpression[] Arguments);

    private CallSite? _callSite;

    /// <summary>A struct marked `@interpolationHandler` has to take the parts: `literal` and `value`.</summary>
    private void CheckInterpolationHandler(TqStruct handler)
    {
        foreach (var name in new[] { "literal", "value" })
            if (handler.TryGetMember(name) is not (IFunctionGroup or TqFunction))
                Error($"'{handler.Name}' is an interpolation handler, so it needs a function '{name}'", handler.SourceLocation);
    }

    /// <summary>
    /// An interpolated string where a `*H` is asked, `H` being a handler (a struct marked `@interpolationHandler`, with `literal` and `value`): the handler is created in a
    /// variable of the function, and each part is given to it in order, so no string is put together:
    ///
    ///     log("x=\{x}!")   =>   { let h = new H(2, 1); h.literal("x="); h.value(x); h.literal("!"); log(&h) }
    ///
    /// The constructor takes the number of characters of the literal parts and the number of values, when `H` declares constructors.
    /// What `literal` and `value` take is chosen as for any call, with the type each value has.
    /// </summary>
    private IrExpression BuildInterpolation(IrStringConcat concat, ITypeRef handlerType, TqStruct handler)
    {
        var location = concat.Location;

        var slot = new IrInterpolationSlot(location);
        types.Set(slot, handlerType);

        var literalLength = concat.Parts.OfType<IrStringConstant>().Sum(part => part.Value.Length);
        var valueCount = concat.Parts.Count(part => part is not IrStringConstant);

        var creation = CreateHandler(handler, location, literalLength, valueCount, concat);
        var steps = new List<IrExpression>();

        foreach (var part in concat.Parts)
        {
            if (part is IrStringConstant { Value.Length: 0 }) continue;

            var name = part is IrStringConstant ? "literal" : "value";
            steps.Add(HandlerStep(slot, handler, name, part));
        }

        var interpolation = new IrInterpolation(location, slot, creation, [..steps]);
        types.Set(interpolation, handlerType);
        return interpolation;
    }

    private IrExpression CreateHandler(TqStruct handler, SourceLocation location, int literalLength, int valueCount, IrStringConcat concat)
    {
        var typeExpression = TypeExpressionOf(new StructTypeReference(handler), location)!;

        IrExpression[] arguments = handler.Constructors.Count == 0
            ? []
            : [Visit(new IrComptimeInt(location, literalLength)), Visit(new IrComptimeInt(location, valueCount)), ..ContextArguments(concat)];

        var creation = new IrNew(location, typeExpression, new IrArgumentsList(location, arguments));
        creation = ResolveConstructor(creation) ?? creation;
        types.Set(creation, new StructTypeReference(handler));
        return creation;
    }

    /// <summary>`h.literal(part)` or `h.value(part)`, the overload chosen by the type of the part.</summary>
    private IrExpression HandlerStep(IrInterpolationSlot slot, TqStruct handler, string name, IrExpression part)
    {
        var member = handler.TryGetMember(name)!;
        var location = part.Location;

        // The name of one function is that function; of several, their group.
        Ref reference;
        List<Overload> overloads;
        if (member is IFunctionGroup group)
        {
            reference = new FunctionGroupTypeReference(group);
            overloads = OverloadsOf(group, true);
        }
        else
        {
            reference = new FunctionTypeReference((TqFunction)member);
            overloads = [ToOverload((TqFunction)member)];
        }

        var access = new IrAccess(location, slot, new IrReference(location, reference));
        var call = new IrCall(location, access, new IrArgumentsList(location, [part]));

        var resolved = ResolveOverload(call, name, overloads) ?? call;
        var returned = ReturnTypeOf(resolved.callee);

        if (returned != null && CompilerStd.Types.IsFailable(returned, out _))
            Error($"'{name}' of '{handler.Name}' cannot fail: the parts of an interpolated string are given one after another, with no place to handle it", location);

        types.Set(resolved, returned);
        return resolved;
    }

    /// <summary>
    /// What the function says its handler takes after the two counts (`@interpolationArgs("this", "level", Level.info)`): `"this"` is the value
    /// the function is called on, another string is the name of one of its parameters (the argument given to it), anything else is a constant
    /// that is evaluated where the call is. They are evaluated again for the handler, so they should be variables or constants.
    /// </summary>
    private IEnumerable<IrExpression> ContextArguments(IrStringConcat concat)
    {
        if (_callSite is not { Function: TqFunction function } site) yield break;
        if (function.Attributes.OfType<TqBuiltinAttribute>().FirstOrDefault(a => a.Kind == BuiltinAttribute.InterpolationArgs) is not { } attribute)
            yield break;

        foreach (var argument in attribute.Arguments)
        {
            switch (argument)
            {
                case IrStringConstant { Value: "this" }:
                    if (site.Receiver == null) Error($"'{function.Name}' is not called on a value, so there is no 'this' to give to the handler", concat.Location);
                    else yield return site.Receiver;
                    break;

                case IrStringConstant { Value: var name }:
                {
                    var index = function.Parameters.ToList().FindIndex(parameter => parameter.Name == name);
                    if (index < 0 || index >= site.Arguments.Length)
                        Error($"'@interpolationArgs' of '{function.Name}' names '{name}', which is not a parameter of it", concat.Location);
                    else if (ReferenceEquals(site.Arguments[index], concat))
                        Error($"'@interpolationArgs' of '{function.Name}' names '{name}', the parameter that takes the interpolated string", concat.Location);
                    else yield return site.Arguments[index];
                    break;
                }

                default:
                    yield return Visit(argument);
                    break;
            }
        }
    }
}
