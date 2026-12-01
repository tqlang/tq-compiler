using System.Text;
using Tqc.Core;

namespace Tqc.Syntax.Nodes;

/// <summary>`condition ? then : else`.</summary>
public record TernaryExpressionNode(
    ExpressionNode Condition,
    TokenNode Question,
    ExpressionNode Then,
    TokenNode Colon,
    ExpressionNode Else
) : ExpressionNode
{
    override internal StringBuilder AppendSyntaxToStringBuilder(StringBuilder sb) => sb
        .AppendSyntaxNode(Condition)
        .AppendSyntaxNode(Question)
        .AppendSyntaxNode(Then)
        .AppendSyntaxNode(Colon)
        .AppendSyntaxNode(Else);

    public override SourceSpan Span => Condition.Span + Else.Span;
}
