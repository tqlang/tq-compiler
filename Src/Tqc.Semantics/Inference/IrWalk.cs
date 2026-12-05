using Tqc.IR.Nodes;

namespace Tqc.Semantics;

/// <summary>The nodes inside a node of the IR, whatever the kind.</summary>
internal static class IrWalk
{
    public static IEnumerable<IrNode> ChildrenOf(IrNode node) => node switch
    {
        IrBody body => body.Children,
        IrMatch match => match.Arms.SelectMany(arm => (arm.Conditions ?? arm.Patterns).Append(arm.Body)).Prepend(match.Subject),
        IrSizeChoice choice => choice.Variants.Select(variant => (IrNode)variant.Expression),
        _ => LifetimeChecker.ChildrenOf(node),
    };

    /// <summary>The node and everything inside it.</summary>
    public static IEnumerable<IrNode> Descendants(IrNode node)
    {
        yield return node;
        foreach (var child in ChildrenOf(node))
        foreach (var inner in Descendants(child))
            yield return inner;
    }
}
