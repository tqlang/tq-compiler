using System.Text;
using Tqc.Core;

namespace Tqc.Syntax.Nodes;

/// <summary>`continue`: goes to the next turn of the closest loop.</summary>
public record ContinueStatementNode(TokenNode ContinueKeyword, TriviaNode[] LeadingTrivia) : StatementNode(LeadingTrivia)
{
    override internal StringBuilder AppendSyntaxToStringBuilder(StringBuilder sb) => sb
        .AppendSyntaxNode(ContinueKeyword)
        .AppendTrivia(LeadingTrivia);

    public override SourceSpan Span => ContinueKeyword.Span;
}
