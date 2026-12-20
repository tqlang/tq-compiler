using System.Collections;
using System.Reflection;
using Tqc.IR.Nodes;

namespace Tqc.Backend.Rust.Lowering;

/// <summary>The nodes inside a node, found by its properties (the IR has no visitor).</summary>
internal static class IrChildren
{
    private static readonly Dictionary<Type, PropertyInfo[]> Cache = [];

    public static IEnumerable<IrNode> Of(IrNode node)
    {
        var type = node.GetType();
        if (!Cache.TryGetValue(type, out var properties))
        {
            properties = type
                .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.GetIndexParameters().Length == 0
                            && (typeof(IrNode).IsAssignableFrom(p.PropertyType)
                                || (p.PropertyType != typeof(string) && typeof(IEnumerable).IsAssignableFrom(p.PropertyType))))
                .ToArray();
            Cache[type] = properties;
        }

        foreach (var property in properties)
        {
            switch (property.GetValue(node))
            {
                case IrNode child:
                    yield return child;
                    break;
                case IEnumerable many:
                    foreach (var item in many)
                        if (item is IrNode element) yield return element;
                    break;
            }
        }
    }
}
