using System.Text;
using Tqc.Core;

namespace Tqc.Syntax.Nodes;

/// <summary>`break`: leaves the closest loop. `break value` gives the value of the closest `catch` and leaves its block.</summary>
public record BreakStatementNode(TokenNode BreakKeyword, ExpressionNode? Value, TriviaNode[] LeadingTrivia) : StatementNode(LeadingTrivia)
{
    override internal StringBuilder AppendSyntaxToStringBuilder(StringBuilder sb) => sb
        .AppendSyntaxNode(BreakKeyword)
        .AppendSyntaxNode(Value)
        .AppendTrivia(LeadingTrivia);

    public override SourceSpan Span => Value == null ? BreakKeyword.Span : BreakKeyword.Span + Value.Span;
}
