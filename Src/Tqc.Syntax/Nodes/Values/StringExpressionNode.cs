using System.Collections.Immutable;
using System.Text;
using Tqc.Core;

namespace Tqc.Syntax.Nodes;

public record StringExpressionNode(
    TokenNode LeftDoubleQuotes,
    StringContentNode[] Contents,
    TokenNode RightDoubleQuotes
) : ExpressionNode
{
    /// <summary>
    /// The strings written on the lines after this one, with nothing but trivia between them: all of them are one string, with a
    /// line feed between each two. They have no `Following` of their own.
    /// </summary>
    public StringExpressionNode[] Following { get; init; } = [];

    override internal StringBuilder AppendSyntaxToStringBuilder(StringBuilder sb)
    {
        sb.AppendSyntaxNode(LeftDoubleQuotes);
        foreach (var i in Contents) sb.AppendSyntaxNode(i);
        sb.AppendSyntaxNode(RightDoubleQuotes);
        foreach (var line in Following) line.AppendSyntaxToStringBuilder(sb);
        return sb;
    }
    
    public override SourceSpan Span => LeftDoubleQuotes.Span + (Following.Length > 0 ? Following[^1].RightDoubleQuotes.Span : RightDoubleQuotes.Span);
}

public abstract record StringContentNode : SyntaxNode;
public record StringCharacterLiteralNode(TokenNode Value) : StringContentNode
{
    override internal StringBuilder AppendSyntaxToStringBuilder(StringBuilder sb) => sb.AppendSyntaxNode(Value);
    public bool IsKnownEscape => ValueOf(Value.Value) != null;

    public char GetCharacterLiteralValue() => ValueOf(Value.Value) ?? throw new NotImplementedException();

    private static char? ValueOf(string escape) => escape switch
    {
        "\\'"  => '\'',
        "\\\"" => '"',
        "\\0"  => '\x00',
        "\\t"  => '\t',
        "\\e"  => '\x1B',
        "\\n"  => '\n',
        "\\r"  => '\r',
        _ => null,
    };
    public override SourceSpan Span => Value.Span;
}
public record StringLiteralNode(TokenNode Value) : StringContentNode
{
    override internal StringBuilder AppendSyntaxToStringBuilder(StringBuilder sb) => sb.AppendSyntaxNode(Value);
    public override SourceSpan Span => Value.Span;
}
/// <summary>
/// `\{value | stage | stage}`: the stages after the value are formats. The first is the format of the value, the next is the format
/// of what it holds (the items of an array), the next of what those hold, and so on.
/// </summary>
public record InterpolatedExpressionNode(TokenNode LeftEscapedBrace, ExpressionNode Expressison, TokenNode RightBrace) : StringContentNode
{
    public FormatStageNode[] Stages { get; init; } = [];

    override internal StringBuilder AppendSyntaxToStringBuilder(StringBuilder sb)
    {
        sb.AppendSyntaxNode(LeftEscapedBrace).AppendSyntaxNode(Expressison);
        foreach (var stage in Stages) sb.AppendSyntaxNode(stage);
        return sb.AppendSyntaxNode(RightBrace);
    }

    public override SourceSpan Span => LeftEscapedBrace.Span + RightBrace.Span;
}

/// <summary>`| 0>6x`: one stage of the format, the text after the `|` (it has none when the stage is empty, as the first of `| | x`).</summary>
public record FormatStageNode(TokenNode Pipe, TokenNode? Text) : SyntaxNode
{
    override internal StringBuilder AppendSyntaxToStringBuilder(StringBuilder sb)
    {
        sb.AppendSyntaxNode(Pipe);
        if (Text != null) sb.AppendSyntaxNode(Text);
        return sb;
    }

    public override SourceSpan Span => Text == null ? Pipe.Span : Pipe.Span + Text.Span;
}
