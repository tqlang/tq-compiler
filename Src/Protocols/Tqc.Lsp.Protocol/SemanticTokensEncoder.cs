namespace Tqc.Lsp.Protocol;

/// <summary>A token of one line: where it starts, how long it is (in UTF-16 code units), and an index into the legend for its type and a bit set for its modifiers.</summary>
public readonly record struct SemanticToken(int Line, int Start, int Length, int Type, int Modifiers);

/// <summary>
/// Encodes tokens as `SemanticTokens.data`: five integers for each, in order of position, with the line and the start
/// relative to the previous token (the start is relative only when they are on the same line).
/// </summary>
public static class SemanticTokensEncoder
{
    public static int[] Encode(IEnumerable<SemanticToken> tokens)
    {
        var sorted = tokens.OrderBy(token => token.Line).ThenBy(token => token.Start).ToList();
        var data = new List<int>(sorted.Count * 5);
        var previousLine = 0;
        var previousStart = 0;

        foreach (var token in sorted)
        {
            var deltaLine = token.Line - previousLine;
            data.Add(deltaLine);
            data.Add(deltaLine == 0 ? token.Start - previousStart : token.Start);
            data.Add(token.Length);
            data.Add(token.Type);
            data.Add(token.Modifiers);
            previousLine = token.Line;
            previousStart = token.Start;
        }

        return [.. data];
    }
}
