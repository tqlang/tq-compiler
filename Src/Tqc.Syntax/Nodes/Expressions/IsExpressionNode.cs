using System.Text;
using Tqc.Core;

namespace Tqc.Syntax.Nodes;

/// <summary>`value is Type` and `value is Type name`: whether the value is of the type; `name` is the value as that type.</summary>
public record IsExpressionNode(ExpressionNode Value, TokenNode Keyword, ExpressionNode Type, IdentifierExpressionNode? Binding) : ExpressionNode
{
    override internal StringBuilder AppendSyntaxToStringBuilder(StringBuilder sb)
    {
        sb.AppendSyntaxNode(Value).AppendSyntaxNode(Keyword).AppendSyntaxNode(Type);
        return Binding != null ? sb.AppendSyntaxNode(Binding) : sb;
    }

    public override SourceSpan Span => Value.Span + (Binding?.Span ?? Type.Span);
}
