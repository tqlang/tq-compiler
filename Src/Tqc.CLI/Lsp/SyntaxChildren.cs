using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using Tqc.Syntax.Nodes;

namespace Tqc.CLI.Lsp;

/// <summary>The nodes inside a node of the syntax tree, whichever its type: its properties that are nodes, lists of them, or tuples with them.</summary>
internal static class SyntaxChildren
{
    private static readonly Dictionary<Type, PropertyInfo[]> Properties = [];

    public static IEnumerable<SyntaxNode> Of(object node, string? except = null)
    {
        foreach (var property in PropertiesOf(node.GetType()))
        {
            if (property.Name == except) continue;
            foreach (var child in Nodes(property.GetValue(node))) yield return child;
        }
    }

    private static PropertyInfo[] PropertiesOf(Type type)
    {
        lock (Properties)
        {
            if (!Properties.TryGetValue(type, out var properties))
                Properties[type] = properties = [.. type
                    .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                    .Where(property => property.GetIndexParameters().Length == 0 && property.Name != nameof(SyntaxNode.Span)
                        && !property.PropertyType.IsPrimitive && property.PropertyType != typeof(string))];
            return properties;
        }
    }

    private static IEnumerable<SyntaxNode> Nodes(object? value)
    {
        switch (value)
        {
            case null or string or TriviaNode or TokenNode: yield break;
            case SyntaxNode node: yield return node; break;
            case ITuple tuple:
                for (var i = 0; i < tuple.Length; i++)
                    foreach (var child in Nodes(tuple[i])) yield return child;
            break;
            case IEnumerable items:
                foreach (var item in items)
                    foreach (var child in Nodes(item)) yield return child;
            break;
        }
    }
}
