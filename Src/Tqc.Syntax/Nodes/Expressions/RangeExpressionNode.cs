using System.Text;
using Tqc.Core;

namespace Tqc.Syntax.Nodes;

/// <summary>
/// `start..end`, `..end` and `start..*`, each one optionally followed by `:step`. The end is not part of the range;
/// `*` says that there is none.
/// </summary>
public record RangeExpressionNode(
    ExpressionNode? From,
    TokenNode DotDot,
    ExpressionNode? To,
    TokenNode? Star,
    TokenNode? StepColon,
    ExpressionNode? Step
) : ExpressionNode
{
    override internal StringBuilder AppendSyntaxToStringBuilder(StringBuilder sb) => sb
        .AppendSyntaxNode(From)
        .AppendSyntaxNode(DotDot)
        .AppendSyntaxNode(To)
        .AppendSyntaxNode(Star)
        .AppendSyntaxNode(StepColon)
        .AppendSyntaxNode(Step);

    public override SourceSpan Span => (From?.Span ?? DotDot.Span) + (Step?.Span ?? To?.Span ?? Star?.Span ?? DotDot.Span);
}
