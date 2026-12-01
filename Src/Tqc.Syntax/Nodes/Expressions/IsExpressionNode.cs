using System.Text;
using Tqc.Core;

namespace Tqc.Syntax.Nodes;

/// <summary>
/// `value is Type` and `value is Type name`: whether the value is of the type; `name` is the value as that type.
/// `value is not Type` (and `value is not Type name`) is the opposite: `Not` is the word `not`.
/// </summary>
public record IsExpressionNode(ExpressionNode Value, TokenNode Keyword, TokenNode? Not, ExpressionNode Type, IdentifierExpressionNode? Binding) : ExpressionNode
{
    override internal StringBuilder AppendSyntaxToStringBuilder(StringBuilder sb)
    {
        sb.AppendSyntaxNode(Value).AppendSyntaxNode(Keyword);
        if (Not != null) sb.AppendSyntaxNode(Not);
        sb.AppendSyntaxNode(Type);
        return Binding != null ? sb.AppendSyntaxNode(Binding) : sb;
    }

    public override SourceSpan Span => Value.Span + (Binding?.Span ?? Type.Span);
}
