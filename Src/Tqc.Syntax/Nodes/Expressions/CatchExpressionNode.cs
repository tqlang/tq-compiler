using System.Text;
using Tqc.Core;

namespace Tqc.Syntax.Nodes;

/// <summary>`value catch { ... }` and `value catch(error) { ... }`: the block runs if the `!T` has an error.</summary>
public record CatchExpressionNode(
    ExpressionNode Exp,
    TokenNode Keyword,
    TokenNode? LeftParenthesis,
    IdentifierExpressionNode? Error,
    TokenNode? RightParenthesis,
    ScopeNode Body
) : ExpressionNode
{
    override internal StringBuilder AppendSyntaxToStringBuilder(StringBuilder sb) => sb
        .AppendSyntaxNode(Exp)
        .AppendSyntaxNode(Keyword)
        .AppendSyntaxNode(LeftParenthesis)
        .AppendSyntaxNode(Error)
        .AppendSyntaxNode(RightParenthesis)
        .AppendSyntaxNode(Body);

    public override SourceSpan Span => Exp.Span + Body.Span;
}
