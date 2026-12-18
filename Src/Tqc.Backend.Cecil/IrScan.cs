using System.Reflection;
using Tqc.Dotnet.ProgramMembers;
using Tqc.IR.Nodes;
using Tqc.IR.ProgramMembers;
using Tqc.IR.ProgramMembers.Tq;
using Tqc.IR.References;

namespace Tqc.Backend.Cecil;

/// <summary>What the emitter needs to know about a body before it emits it.</summary>
internal static class IrScan
{
    /// <summary>
    /// The variables whose reference is taken: the ones that need a `Box` (see ModuleEmitter.Hierarchy), because `&x` is the object that has
    /// the variable. A variable that is only used by its value is a local of the method, and its address is `ldloca`.
    /// </summary>
    public static HashSet<IrLocal> VariablesWithReference(IrNode? body, IReadOnlyDictionary<object, PointerSite> pointers)
    {
        var needed = new HashSet<IrLocal>(ReferenceEqualityComparer.Instance);
        if (body == null) return needed;

        var nodes = Descendants(body).ToList();

        // What is a statement by itself does not use what it returns, and nor does a call that is made on it (`x.write("a").write("b")`:
        // the second call is made on `x`, not on what the first one gives).
        var unused = new HashSet<IrNode>(nodes.OfType<IrExpressionStatement>().Select(statement => (IrNode)statement.Expression), ReferenceEqualityComparer.Instance);
        foreach (var call in nodes.OfType<IrCall>())
        {
            if (call.callee is IrAccess { baseExpr: IrCall chained }) unused.Add(chained);
        }

        foreach (var node in nodes)
        {
            switch (node)
            {
                // `&x`
                case IrAddressOf { Operand: IrReference { Reference: LocalReference local } }:
                    // Unless the inference says that every use of this address is a `ref`: then it is `ldloca`.
                    if (pointers.TryGetValue((local.Local.name, local.Local.Location), out var site) && !site.IsBox) break;
                    needed.Add(local.Local);
                    break;

                // A `[TqReturnsSelf]` call whose result is used: what it gives is the reference of the variable it was made on.
                case IrCall call when !unused.Contains(call) && ReturnsSelf(call):
                {
                    IrExpression receiver = call;
                    while (receiver is IrCall inner && ReturnsSelf(inner)) receiver = ((IrAccess)inner.callee).baseExpr;
                    if (receiver is IrReference { Reference: LocalReference root }) needed.Add(root.Local);
                    break;
                }
            }
        }

        return needed;
    }

    private static bool ReturnsSelf(IrCall call) =>
        call.callee is IrAccess { access.Reference: FunctionTypeReference { Function: DotnetMethod { Role: MethodRole.ReturnsSelf, IsStatic: false } } };

    private static IEnumerable<IrNode> Descendants(IrNode node)
    {
        yield return node;
        foreach (var child in ChildrenOf(node))
        foreach (var inner in Descendants(child))
            yield return inner;
    }

    private static readonly Dictionary<Type, PropertyInfo[]> Properties = [];

    private static IEnumerable<IrNode> ChildrenOf(IrNode node)
    {
        switch (node)
        {
            case IrBody body: return body.Children;
            case IrMatch match: return match.Arms.SelectMany(arm => (arm.Conditions ?? arm.Patterns).Append(arm.Body)).Prepend(match.Subject);
            case IrSizeChoice choice: return choice.Variants.Select(variant => (IrNode)variant.Expression);
        }

        return Declared(node);
    }

    private static IEnumerable<IrNode> Declared(IrNode node)
    {
        var type = node.GetType();
        PropertyInfo[] properties;
        lock (Properties)
        {
            if (!Properties.TryGetValue(type, out properties!))
            {
                properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                    .Where(property => property.Name != "EqualityContract" && property.GetIndexParameters().Length == 0
                                       && (typeof(IrNode).IsAssignableFrom(property.PropertyType)
                                           || (property.PropertyType.IsArray && typeof(IrNode).IsAssignableFrom(property.PropertyType.GetElementType()))))
                    .ToArray();
                Properties[type] = properties;
            }
        }

        foreach (var property in properties)
        {
            switch (property.GetValue(node))
            {
                case IrNode child: yield return child; break;
                case IrNode[] children:
                    foreach (var element in children) yield return element;
                    break;
            }
        }
    }
}
