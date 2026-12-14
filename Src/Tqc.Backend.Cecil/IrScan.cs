using System.Reflection;
using Tqc.Dotnet.ProgramMembers;
using Tqc.IR.Nodes;
using Tqc.IR.ProgramMembers;
using Tqc.IR.References;

namespace Tqc.Backend.Cecil;

/// <summary>What the emitter needs to know about a body before it emits it.</summary>
internal static class IrScan
{
    /// <summary>
    /// The variables whose reference is taken: the ones that need a `Box` (see ModuleEmitter.Hierarchy), because `&x` is the object that has
    /// the variable. A variable that is only used by its value is a local of the method, and its address is `ldloca`.
    /// </summary>
    public static HashSet<IrLocal> VariablesWithReference(IrNode? body)
    {
        var needed = new HashSet<IrLocal>(ReferenceEqualityComparer.Instance);
        if (body == null) return needed;

        var nodes = Descendants(body).ToList();

        // What is a statement by itself does not use what it returns.
        var discarded = new HashSet<IrNode>(nodes.OfType<IrExpressionStatement>().Select(statement => (IrNode)statement.Expression), ReferenceEqualityComparer.Instance);

        foreach (var node in nodes)
        {
            switch (node)
            {
                // `&x`
                case IrAddressOf { Operand: IrReference { Reference: LocalReference local } }:
                    needed.Add(local.Local);
                    break;

                // `x.write("a").write("b")`: what a `[TqReturnsSelf]` call gives is the reference it was made on.
                case IrCall { callee: IrAccess { baseExpr: IrReference { Reference: LocalReference receiver }, access.Reference: FunctionTypeReference { Function: DotnetMethod { Role: MethodRole.ReturnsSelf } } } } call
                    when !discarded.Contains(call):
                    needed.Add(receiver.Local);
                    break;
            }
        }

        return needed;
    }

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
