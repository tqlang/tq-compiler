using System.Collections;
using System.Runtime.CompilerServices;
using System.Reflection;
using Tqc.Core;
using Tqc.IR.ProgramMembers;
using Tqc.IR.References;
using Tqc.Lsp.Protocol;
using Tqc.Semantics;
using Tqc.Syntax;
using Tqc.Syntax.Nodes;

namespace Tqc.CLI.Lsp;

/// <summary>
/// The tokens the editor colors by what a name is, per file. The names where something is declared come from the syntax tree, which
/// knows where each one is; the names that use something come from what the compiler resolved (<see cref="ReferenceRecorder"/>).
/// Keywords, literals and the types the language names are left to the grammar of the editor.
/// </summary>
internal static class SemanticTokenCollector
{
    public static readonly string[] TokenTypes = ["namespace", "type", "struct", "function", "method", "parameter", "variable", "property"];
    public static readonly string[] TokenModifiers = ["declaration"];

    private const int Namespace = 0, Type = 1, Struct = 2, Function = 3, Method = 4, Parameter = 5, Variable = 6, Property = 7;
    private const int Declaration = 1;

    public static Dictionary<string, SemanticToken[]> Collect(SyntaxNamespaceContainer root, ReferenceRecorder recorder)
    {
        var files = new Dictionary<string, Dictionary<(int Line, int Start), SemanticToken>>();

        Dictionary<(int, int), SemanticToken> FileOf(string path)
        {
            path = Path.GetFullPath(path);
            if (!files.TryGetValue(path, out var tokens)) files[path] = tokens = [];
            return tokens;
        }

        // The uses first: a declaration at the same place is the one that stays.
        foreach (var (location, reference) in recorder.References)
        {
            var span = location.span;
            if (span.LineStart != span.LineEnd || span.ColEnd <= span.ColStart) continue;
            if (Classify(reference) is not { } type) continue;

            FileOf(location.filePath)[(span.LineStart, span.ColStart)] = new(span.LineStart, span.ColStart, span.ColEnd - span.ColStart, type, 0);
        }

        foreach (var tree in Trees(root))
        {
            var tokens = FileOf(tree.FilePath);
            Walk(tree.Root, new Context(false, false), (identifier, type) =>
            {
                var token = identifier.Token;
                tokens[(token.Line, token.Column)] = new(token.Line, token.Column, token.Value.Length, type, Declaration);
            });
        }

        return files.ToDictionary(file => file.Key, file => file.Value.Values.ToArray());
    }

    private static IEnumerable<SyntaxTree> Trees(SyntaxNamespaceContainer container) =>
        container.Trees.Concat(container.Namespaces.SelectMany(Trees));

    private static int? Classify(Ref reference) => reference switch
    {
        NamespaceReference => Namespace,
        StructTypeReference or TypeMetaReference { Type: IStruct } => Struct,
        TypeMetaReference or TypedefTypeReference or ProtocolTypeReference or GenericParameterTypeRef => Type,
        FunctionTypeReference { Function: IMethod } => Method,
        FunctionTypeReference => Function,
        FunctionGroupTypeReference { FunctionGroup: var group } => IsMethodGroup(group) ? Method : Function,
        FieldReference or BackingFieldReference or PropertyReference => Property,
        LocalReference => Variable,
        ParameterReference => Parameter,
        // The types of the language (`u8`, `string`), `this`, and what is not resolved are the grammar's.
        _ => null,
    };

    private static bool IsMethodGroup(IFunctionGroup group) => group switch
    {
        Tqc.IR.ProgramMembers.Tq.TqFunctionGroup tq => tq.Functions.Any(function => function is IMethod),
        Tqc.Dotnet.ProgramMembers.DotnetMethodGroup => true,
        _ => false,
    };

    /// <param name="InStruct">Inside the body of a struct: its functions are methods.</param>
    /// <param name="InTypeParameters">In the parameters of a struct, which are types.</param>
    private readonly record struct Context(bool InStruct, bool InTypeParameters);

    private static void Walk(object? node, Context context, Action<IdentifierExpressionNode, int> declare)
    {
        switch (node)
        {
            case null or string: return;

            case StructDeclarationNode @struct:
                declare(@struct.Name, Struct);
                if (@struct.Parameters != null) Walk(@struct.Parameters, context with { InTypeParameters = true }, declare);
                WalkChildren(@struct, context with { InStruct = true }, declare, except: nameof(StructDeclarationNode.Parameters));
            return;

            case TypedefDeclarationNode typedef:
                declare(typedef.Name, Type);
            break;

            case FunctionDeclarationNode function:
                declare(function.Name, context.InStruct ? Method : Function);
                // The functions inside a function are not methods, nor are the ones in a nested struct unless it is one.
                WalkChildren(function, context with { InStruct = false }, declare);
            return;

            case FieldDeclarationNode field: declare(field.Name, Property); break;
            case PropertyDeclarationNode property: declare(property.Name, Property); break;
            case LocalExpressionNode local: declare(local.Name, Variable); break;
            case ParameterNode parameter: declare(parameter.Name, context.InTypeParameters ? Type : Parameter); break;

            case ForStatementNode @for:
                declare(@for.Item, Variable);
                if (@for.Index != null) declare(@for.Index, Variable);
            break;
        }

        WalkChildren(node, context, declare);
    }

    private static readonly Dictionary<Type, PropertyInfo[]> ChildProperties = [];

    private static void WalkChildren(object node, Context context, Action<IdentifierExpressionNode, int> declare, string? except = null)
    {
        PropertyInfo[] properties;
        lock (ChildProperties)
        {
            var type = node.GetType();
            if (!ChildProperties.TryGetValue(type, out properties!))
                ChildProperties[type] = properties = [.. type
                    .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                    .Where(property => property.GetIndexParameters().Length == 0 && property.Name != nameof(SyntaxNode.Span)
                        && !property.PropertyType.IsPrimitive && property.PropertyType != typeof(string))];
        }

        foreach (var property in properties)
        {
            if (property.Name == except) continue;
            WalkValue(property.GetValue(node), context, declare);
        }
    }

    private static void WalkValue(object? value, Context context, Action<IdentifierExpressionNode, int> declare)
    {
        switch (value)
        {
            case null or string or TriviaNode or TokenNode: return;
            case SyntaxNode node: Walk(node, context, declare); return;
            case ITuple tuple:
                for (var i = 0; i < tuple.Length; i++) WalkValue(tuple[i], context, declare);
            return;
            case IEnumerable items:
                foreach (var item in items) WalkValue(item, context, declare);
            return;
        }
    }
}
