using System.Text;
using Tqc.Lsp.Protocol;
using Tqc.Lsp.Protocol.Types;

namespace Tqc.CLI.Lsp;

/// <summary>
/// What the editor can fold, read from the text: what is between a `{`, a `[` or a `(` and its closing one when they are on different
/// lines (the one of an import list is of the kind `imports`), runs of line comments and `###` blocks (of the kind `comment`).
/// It does not use the syntax tree, because that does not exist while the code has an error, and that is when most is folded.
///
/// The range goes from the line of the opening one to the line of the closing one, the closing one included: the editor leaves the
/// first line and `⋯`, and the closing bracket is shown by the extension after it, so a collapsed block reads `{⋯}` and a list `[⋯]`.
/// </summary>
internal static class FoldingRangeCollector
{
    private enum FrameKind { Bracket, Interpolation, String }

    /// <param name="Char">The opening bracket, or the quote of a string.</param>
    private readonly record struct Frame(FrameKind Kind, char Char, int Line, string? RangeKind = null);

    /// <summary>A `{` on a line that starts with `import` (`import Std.{`), or inside a list like that (`Collections.{`).</summary>
    private static bool IsImportList(string text, int brace, List<Frame> stack)
    {
        if (stack.Count > 0 && stack[^1].RangeKind == FoldingRangeKind.Imports) return true;
        var start = text.LastIndexOf('\n', Math.Max(brace - 1, 0)) + 1;
        return text.AsSpan(start, brace - start).TrimStart().StartsWith("import ");
    }

    public static FoldingRange[] Collect(string text)
    {
        var ranges = new List<FoldingRange>();
        var stack = new List<Frame>();     // brackets, expressions in strings (`\{ }`) and strings that are open: the last is where the text is
        var word = new StringBuilder();    // the name being read

        var line = 0;
        var lineHasCode = false;           // something that is not a comment came before on this line
        var run = (First: -1, Last: -1);   // lines of `#` comments, one after the other, each with nothing else on its line

        void EndRun()
        {
            if (run.First >= 0 && run.Last > run.First) ranges.Add(new FoldingRange(run.First, run.Last) { Kind = FoldingRangeKind.Comment });
            run = (-1, -1);
        }

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];

            if (c == '\n')
            {
                line++;
                lineHasCode = false;
                word.Clear();
                // A string ends with its line: one that is not closed does not take the rest of the file.
                if (stack is [.., { Kind: FrameKind.String }]) stack.RemoveAt(stack.Count - 1);
                continue;
            }

            if (stack is [.., { Kind: FrameKind.String, Char: var quote }])
            {
                if (c == '\\' && i + 1 < text.Length)
                {
                    // `\{` opens an expression in the string: code again, until the `}` that closes it.
                    if (text[i + 1] == '{') stack.Add(new Frame(FrameKind.Interpolation, '{', line));
                    if (text[i + 1] != '\n') i++;
                }
                else if (c == quote) stack.RemoveAt(stack.Count - 1);
                continue;
            }

            if (c is ' ' or '\t' or '\r') { word.Clear(); continue; }

            if (c == '#')
            {
                var start = line;
                var alone = !lineHasCode;
                word.Clear();

                if (i + 2 < text.Length && text[i + 1] == '#' && text[i + 2] == '#')
                {
                    i += 3;
                    while (i < text.Length && !(text[i] == '#' && i + 2 < text.Length && text[i + 1] == '#' && text[i + 2] == '#'))
                    {
                        if (text[i] == '\n') line++;
                        i++;
                    }
                    i += 2;
                    EndRun();
                    if (line > start) ranges.Add(new FoldingRange(start, line) { Kind = FoldingRangeKind.Comment });
                    lineHasCode = true;
                }
                else
                {
                    while (i + 1 < text.Length && text[i + 1] != '\n') i++;
                    if (!alone) EndRun();
                    else if (run.First >= 0 && run.Last == start - 1) run.Last = start;
                    else { EndRun(); run = (start, start); }
                }
                continue;
            }

            EndRun();
            lineHasCode = true;

            if (char.IsLetterOrDigit(c) || c == '_') { word.Append(c); continue; }

            word.Clear();

            switch (c)
            {
                case '"' or '\'':
                    stack.Add(new Frame(FrameKind.String, c, line));
                    break;

                case '{' or '[' or '(':
                    stack.Add(new Frame(FrameKind.Bracket, c, line, c == '{' && IsImportList(text, i, stack) ? FoldingRangeKind.Imports : null));
                    break;

                case '}' or ']' or ')':
                    var opening = c switch { '}' => '{', ']' => '[', _ => '(' };
                    // The one that closes is the last that is open of its kind; what is open after it was not closed (an error), and goes.
                    var index = stack.FindLastIndex(frame => frame.Kind == FrameKind.Bracket ? frame.Char == opening : frame.Kind == FrameKind.Interpolation && opening == '{');
                    if (index < 0) break;

                    var frame = stack[index];
                    stack.RemoveRange(index, stack.Count - index);
                    if (frame.Kind == FrameKind.Bracket && line > frame.Line) ranges.Add(new FoldingRange(frame.Line, line) { Kind = frame.RangeKind });
                    break;
            }

        }

        EndRun();

        // Two ranges that begin on the same line (`f([` ... `])`) cannot both be folded: the one that holds the other stays.
        return [.. ranges
            .GroupBy(range => range.StartLine)
            .Select(group => group.OrderByDescending(range => range.EndLine).First())
            .OrderBy(range => range.StartLine).ThenBy(range => range.EndLine)];
    }
}
