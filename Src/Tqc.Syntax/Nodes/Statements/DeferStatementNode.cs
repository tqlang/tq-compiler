using System.Text;
using Tqc.Core;

namespace Tqc.Syntax.Nodes;

/// <summary>
/// `defer statement` and `errdefer statement`: runs the statement when the block is left (`errdefer`, only when it is left by an error).
/// `errdefer (name) statement` also names the error.
/// </summary>
public record DeferStatementNode(
    TokenNode Keyword, TokenNode? LeftParenthesis, IdentifierExpressionNode? Error, TokenNode? RightParenthesis, StatementNode Statement,
    TriviaNode[] LeadingTrivia) : StatementNode(LeadingTrivia)
{
    public bool IsErrorOnly => Keyword.Value == "errdefer";

    override internal StringBuilder AppendSyntaxToStringBuilder(StringBuilder sb) => sb
        .AppendSyntaxNode(Keyword)
        .AppendSyntaxNode(LeftParenthesis)
        .AppendSyntaxNode(Error)
        .AppendSyntaxNode(RightParenthesis)
        .AppendSyntaxNode(Statement)
        .AppendTrivia(LeadingTrivia);

    public override SourceSpan Span => Keyword.Span + Statement.Span;
}
