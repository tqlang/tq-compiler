using System.Text;
using Tqc.Core;

namespace Tqc.Syntax.Nodes;

/// <summary>`'a'`, `'\n'` or `'\u{1F600}'`: one Unicode codepoint, of the type `char`.</summary>
public record CharacterExpressionNode(TokenNode LeftQuote, TokenNode[] Content, TokenNode RightQuote, int CodePoint) : ExpressionNode
{
    override internal StringBuilder AppendSyntaxToStringBuilder(StringBuilder sb)
    {
        sb.AppendSyntaxNode(LeftQuote);
        foreach (var token in Content) sb.AppendSyntaxNode(token);
        return sb.AppendSyntaxNode(RightQuote);
    }

    public override SourceSpan Span => LeftQuote.Span + RightQuote.Span;
}
