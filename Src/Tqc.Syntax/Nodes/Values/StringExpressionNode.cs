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

/// <summary>`| width = 4, right`: the options of one stage, separated by commas. It may have none.</summary>
public record FormatStageNode(TokenNode Pipe, FormatOptionNode[] Options) : SyntaxNode
{
    override internal StringBuilder AppendSyntaxToStringBuilder(StringBuilder sb)
    {
        sb.AppendSyntaxNode(Pipe);
        foreach (var option in Options) sb.AppendSyntaxNode(option);
        return sb;
    }

    public override SourceSpan Span => Options.Length == 0 ? Pipe.Span : Pipe.Span + Options[^1].Span;
}

/// <summary>`right` or `width = 4`.</summary>
public record FormatOptionNode(TokenNode Name, TokenNode? EqualsSign, ExpressionNode? Value, TokenNode? Comma) : SyntaxNode
{
    override internal StringBuilder AppendSyntaxToStringBuilder(StringBuilder sb)
    {
        sb.AppendSyntaxNode(Name);
        if (EqualsSign != null) sb.AppendSyntaxNode(EqualsSign);
        if (Value != null) sb.AppendSyntaxNode(Value);
        if (Comma != null) sb.AppendSyntaxNode(Comma);
        return sb;
    }

    public override SourceSpan Span => Comma != null ? Name.Span + Comma.Span : Value != null ? Name.Span + Value.Span : EqualsSign != null ? Name.Span + EqualsSign.Span : Name.Span;
}
