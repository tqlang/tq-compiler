using System.Text;
using Tqc.Core;

namespace Tqc.Syntax.Nodes;

/// <summary>`import Std.{ Test, Collections.{ self, List as L } }`</summary>
public record ImportDirectiveNode(
    TokenNode ImportToken,
    ImportTreeNode Tree,
    TriviaNode[] LeadingTrivia
) : SyntaxNode
{
    override internal StringBuilder AppendSyntaxToStringBuilder(StringBuilder sb) => sb
        .AppendSyntaxNode(ImportToken)
        .AppendSyntaxNode(Tree)
        .AppendTrivia(LeadingTrivia);

    public override SourceSpan Span => ImportToken.Span + Tree.Span;
}

/// <summary>
/// A path, then one of: nothing (the last name is imported), `as name`, or `.{ items }`. In a group `self` is the path
/// that the group is under.
/// </summary>
public record ImportTreeNode(
    (TokenNode name, TokenNode? dot)[] Path,
    ImportGroupNode? Group,
    TokenNode? AsKeyword,
    IdentifierExpressionNode? Alias
) : SyntaxNode
{
    public string[] Segments => Path.Select(segment => segment.name.Value!).ToArray();

    override internal StringBuilder AppendSyntaxToStringBuilder(StringBuilder sb)
    {
        foreach (var (name, dot) in Path)
        {
            sb.AppendSyntaxNode(name);
            if (dot != null) sb.AppendSyntaxNode(dot);
        }

        return sb.AppendSyntaxNode(Group).AppendSyntaxNode(AsKeyword).AppendSyntaxNode(Alias);
    }

    public override SourceSpan Span => Path[0].name.Span + SourceSpan.FirstAndLastNotNull(Path[^1].name, Group, Alias);
}

public record ImportGroupNode(
    TokenNode LeftBrace,
    (ImportTreeNode item, TokenNode? comma)[] Items,
    TokenNode RightBrace
) : SyntaxNode
{
    override internal StringBuilder AppendSyntaxToStringBuilder(StringBuilder sb)
    {
        sb.AppendSyntaxNode(LeftBrace);
        foreach (var (item, comma) in Items)
        {
            sb.AppendSyntaxNode(item);
            if (comma != null) sb.AppendSyntaxNode(comma);
        }

        return sb.AppendSyntaxNode(RightBrace);
    }

    public override SourceSpan Span => LeftBrace.Span + RightBrace.Span;
}
