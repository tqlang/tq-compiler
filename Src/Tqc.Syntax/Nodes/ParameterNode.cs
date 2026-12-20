using System.Text;
using Tqc.Core;

namespace Tqc.Syntax.Nodes;

public record ParameterNode(ExpressionNode Type, IdentifierExpressionNode Name, AttributeNode? Attribute = null) : SyntaxNode
{
    override internal StringBuilder AppendSyntaxToStringBuilder(StringBuilder sb) => sb.AppendSyntaxNode(Attribute).AppendSyntaxNode(Type).AppendSyntaxNode(Name);
    public override SourceSpan Span => (Attribute?.Span ?? Type.Span) + Name.Span;
}
