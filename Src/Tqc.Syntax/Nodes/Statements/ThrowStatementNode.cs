using System.Text;
using Tqc.Core;

namespace Tqc.Syntax.Nodes;

/// <summary>`throw value`: returns the error from a function that returns a `!T`.</summary>
public record ThrowStatementNode(TokenNode ThrowKeyword, ExpressionNode Value, TriviaNode[] LeadingTrivia) : StatementNode(LeadingTrivia)
{
    override internal StringBuilder AppendSyntaxToStringBuilder(StringBuilder sb) => sb
        .AppendSyntaxNode(ThrowKeyword)
        .AppendSyntaxNode(Value)
        .AppendTrivia(LeadingTrivia);

    public override SourceSpan Span => ThrowKeyword.Span + Value.Span;
}
