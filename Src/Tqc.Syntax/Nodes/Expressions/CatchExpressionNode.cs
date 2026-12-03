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
    ScopeNode? Body
) : ExpressionNode
{
    /// <summary>`x catch <expression>`: the value when there is an error (no block, and no name for the error).</summary>
    public ExpressionNode? Fallback { get; init; }

    override internal StringBuilder AppendSyntaxToStringBuilder(StringBuilder sb) => sb
        .AppendSyntaxNode(Exp)
        .AppendSyntaxNode(Keyword)
        .AppendSyntaxNode(LeftParenthesis)
        .AppendSyntaxNode(Error)
        .AppendSyntaxNode(RightParenthesis)
        .AppendSyntaxNode(Body)
        .AppendSyntaxNode(Fallback);

    public override SourceSpan Span => Exp.Span + (Body?.Span ?? Fallback?.Span ?? Keyword.Span);
}
