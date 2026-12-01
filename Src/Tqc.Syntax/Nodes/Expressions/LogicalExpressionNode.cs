using System.Text;
using Tqc.Core;

namespace Tqc.Syntax.Nodes;

/// <summary>`left and right` and `left or right`: the right side is evaluated only when the left does not decide.</summary>
public record LogicalExpressionNode(ExpressionNode Left, TokenNode Op, ExpressionNode Right) : ExpressionNode
{
    override internal StringBuilder AppendSyntaxToStringBuilder(StringBuilder sb) => sb
        .AppendSyntaxNode(Left)
        .AppendSyntaxNode(Op)
        .AppendSyntaxNode(Right);

    public override SourceSpan Span => Left.Span + Right.Span;
}
