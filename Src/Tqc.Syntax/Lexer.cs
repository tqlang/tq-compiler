using System.Buffers;
using System.Text;
using Tqc.Core;

namespace Tqc.Syntax;

internal class Lexer(string Source, string Path)
{
    private int _cursorPosition;
    private int _lastPosition;
    
    private int _line;
    private int _column;
    
    public LexerMode Mode = LexerMode.Normal;
    public enum LexerMode { Normal, String, Format }
    
    public bool IsEof() => _cursorPosition >= Source.Length;

    /// <summary>The line and the column after the last token read.</summary>
    public (int Line, int Column) Position => (_line, _column);

    /// <summary>The name that stands in for the member being typed at the cursor. It is not a valid identifier.</summary>
    public const string CompletionMarker = "<cursor>";

    /// <summary>
    /// Where the user is typing, if the file is being read to complete something. After a `.`, the member
    /// at that position comes out as an identifier named <see cref="CompletionMarker"/>: when the name is
    /// empty (`a.` and the end of the line), a zero-width one is made up, so the parser does not take the next
    /// line as the name; when the name is half typed, it is replaced.
    /// </summary>
    public (int Line, int Column)? Cursor { get; init; }

    private bool _pendingMarker;
    private bool _afterDot;
    private int _dotLine, _dotColumn;

    public TokenValue NextToken()
    {
        if (_pendingMarker)
        {
            _pendingMarker = false;
            return new TokenValue(CompletionMarker, TokenKind.Identifier, _line, _column);
        }

        var token = Mode switch
        {
            LexerMode.Normal => NextGenericToken(),
            LexerMode.String => NextStringToken(),
            LexerMode.Format => NextFormatToken(),
            _                => throw new InvalidOperationException()
        };

        return Cursor is { } cursor && Mode == LexerMode.Normal ? ApplyCursor(token, cursor) : token;
    }

    private TokenValue ApplyCursor(TokenValue token, (int Line, int Column) cursor)
    {
        var adjacent = _afterDot && token.Line == _dotLine && token.Column == _dotColumn;
        _afterDot = false;

        switch (token.kind)
        {
            case TokenKind.Dot:
                _afterDot = true;
                (_dotLine, _dotColumn) = (_line, _column);
                // A name that already starts here is handled when it comes.
                if ((_line, _column) == cursor && !(!IsEof() && PeekRune().IsIdentifierStart()))
                    _pendingMarker = true;
                break;

            case TokenKind.Identifier when adjacent
                && cursor.Line == token.Line
                && cursor.Column >= token.Column
                && cursor.Column <= token.Column + token.value.Length:
                return token with { value = CompletionMarker };
        }

        return token;
    }
    
    private TokenValue NextGenericToken()
    {
        var c = NextRune();
        if (c.Value is ' ' or '\t') return GetTokenValue(TokenKind.Whitespace);

        switch (c.Value)
        {
            case '\n' when NextRuneIf('\r'):
            case '\r' when NextRuneIf('\n'):
            case '\n' or '\r':
                return GetTokenValue(TokenKind.LineFeed);

            case ';': return GetTokenValue(TokenKind.Semicolon);
            
            case '(': return GetTokenValue(TokenKind.LeftParenthesis);
            case ')': return GetTokenValue(TokenKind.RightParenthesis);
            case '{': return GetTokenValue(TokenKind.LeftBrace);
            case '}': return GetTokenValue(TokenKind.RightBrace);
            case '[': return GetTokenValue(TokenKind.LeftBracket);
            case ']': return GetTokenValue(TokenKind.RightBracket);
            
            case '&': return GetTokenValue(TokenKind.Ampersand);
            case '?': return GetTokenValue(TokenKind.QuestionMark);
            case '@': return GetTokenValue(TokenKind.At);
            case ':': return GetTokenValue(TokenKind.Colon);
            
            case '\'': return GetTokenValue(TokenKind.Quote);
            case '"': return GetTokenValue(TokenKind.DoubleQuote);
            
            case '.' when NextRuneIf('.'): return GetTokenValue(TokenKind.DotDot);
            case '.' when NextRuneIf('?'): return GetTokenValue(TokenKind.DotQuestion);
            case '.': return GetTokenValue(TokenKind.Dot);
            case ',': return GetTokenValue(TokenKind.Comma);
            case '|': return GetTokenValue(TokenKind.Pipe);
            
            // `<<` and `>>` shift, and with a `%` after them the amount is masked to the size of the type.
            case '<':
            {
                if (NextRuneIf('=')) return GetTokenValue(TokenKind.LessEqual);
                if (NextRuneIf('<')) return GetTokenValue(NextRuneIf('%') ? TokenKind.BitShiftLeftWrap : TokenKind.BitShiftLeft);
                return GetTokenValue(TokenKind.LeftAngle);
            }
            case '>':
            {
                if (NextRuneIf('=')) return GetTokenValue(TokenKind.GreaterEqual);
                if (NextRuneIf('>')) return GetTokenValue(NextRuneIf('%') ? TokenKind.BitShiftRightWrap : TokenKind.BitShiftRight);
                return GetTokenValue(TokenKind.RightAngle);
            }
            
            case '+':
                return GetTokenValue(
                    NextRuneIf('=') ? TokenKind.AddAssign 
                    : NextRuneIf('+') ? TokenKind.Increment
                    : NextRuneIf('%') ? TokenKind.AddWrap
                    : NextRuneIf('|') ? TokenKind.AddOnBounds
                    : TokenKind.Plus
                );
            case '-':
                return GetTokenValue(
                    NextRuneIf('=') ? TokenKind.SubAssign 
                    : NextRuneIf('-') ? TokenKind.Decrement
                    : NextRuneIf('%') ? TokenKind.SubWrap
                    : NextRuneIf('|') ? TokenKind.SubOnBounds
                    : TokenKind.Minus
                );
            case '*':
                return GetTokenValue(
                    NextRuneIf('=') ? TokenKind.MulAssign
                    : NextRuneIf('%') ? TokenKind.MulWrap
                    : NextRuneIf('|') ? TokenKind.MulOnBounds
                    : TokenKind.Star
                );
            case '/':
                return GetTokenValue(
                    NextRuneIf('=') ? TokenKind.DivAssign
                    : NextRuneIf('_') ? TokenKind.DivFloor
                    : NextRuneIf('^') ? TokenKind.DivCeil
                    : TokenKind.Slash
                );
            case '%':
                return GetTokenValue(
                    NextRuneIf('=') ? TokenKind.RestAssign
                    : TokenKind.Rest
                );
            
            case '=':
                if (NextRuneIf('>')) return GetTokenValue(TokenKind.FatArrow);
                return GetTokenValue(
                    NextRuneIf('=')
                    ? NextRuneIf('=')
                        ? TokenKind.ExactEquals
                        : TokenKind.EqualsEquals
                    : NextRuneIf('>') ? TokenKind.FatRightArrow
                    : TokenKind.Equals);
            
            case '!':
                return GetTokenValue(
                    NextRuneIf('=')
                    ? NextRuneIf('=')
                        ? TokenKind.NotExactEquals
                        : TokenKind.NotEqualsEquals
                    : TokenKind.Bang);
            
            case '~': return GetTokenValue(TokenKind.Tilde);

            case '⋏': return GetTokenValue(TokenKind.BitwiseAnd);
            case '⋎': return GetTokenValue(TokenKind.BitwiseOr);
            case '⊕': return GetTokenValue(TokenKind.BitwiseXor);
        }
         
        if (c.IsDecimalDigit())
        {
            var numBase = 10;
            var isFloating = false;
        
            if (c.Value == '0' && !IsEof()) // verify different bases
            {
                switch (PeekRune().ToLowerInvariant().Value)
                {
                    case 'x':
                    {
                        numBase = 16;
                        NextRune();
                    } break;
                    
                    // case 'o':
                    // {
                    //     numBase = 8;
                    //     NextChar();
                    // } break;
                    
                    case 'b':
                    {
                        numBase = 2;
                        NextRune();
                    } break;
                }
            }

            while (!IsEof())
            {
                var cc = (char)PeekRune().Value;
                if (cc == '.')
                {
                    // `0..10` is the range from 0 to 10: the dots are not part of the number.
                    if (numBase != 10 || isFloating || NextIs(1, '.')) break;

                    isFloating = true;
                    _ = NextRune();
                    continue;
                }

                var d = PeekRune();
                if (d.Value != '_')
                {
                    if (numBase == 10 && !d.IsDecimalDigit()) break;
                    if (numBase == 16 && !d.IsHexDigit()) break;
                    if (numBase == 2 && !d.IsBinaryDigit()) break;
                }

                NextRune();
            }

            return GetTokenValue(isFloating ? TokenKind.FloatingNumberLiteral : TokenKind.IntegerNumberLiteral);

        }

        // Build identifier token
        if (c.IsIdentifierStart())
        {
            while (!IsEof() && PeekRune().IsIdentifierPart()) NextRune();
            return GetTokenValue(TokenKind.Identifier);
        }
        
        // Build comment
        if (c.Value == '#')
        {
            if (!IsEof() && PeekRune().Value == '#')
            {
                NextRune();
                
                while (!IsEof())
                {
                    if (PeekRune().Value == '#')
                    {
                        NextRune();
                        if (IsEof() || PeekRune().Value != '#') continue;
                        NextRune();
                        if (IsEof() || PeekRune().Value != '#') continue;
                        NextRune();
                        break;
                    }
                    
                    NextRune();
                }
            }
            else
            {
                while (!IsEof() && PeekRune().Value != '\n' && PeekRune().Value != '\r') NextRune();
            }

            return GetTokenValue(TokenKind.Comment);
        }
        
        // unrecognized character
        throw new SyntaxError($"Unrecognized character '{c}'", new SourceLocation(Path, _line, _column, _line, _column + 1));
    }
    /// <summary>
    /// What is after a `|` in `\{x | 0>6x | 4}`: a `|` or the `}` that closes it, or the text of the format, which is not code and
    /// goes to the next `|` or `}` (a text between single quotes, as the separator `'; '`, may have them).
    /// </summary>
    private TokenValue NextFormatToken()
    {
        switch (PeekRune().Value)
        {
            case '|': NextRune(); return GetTokenValue(TokenKind.Pipe);
            case '}': NextRune(); return GetTokenValue(TokenKind.RightBrace);
        }

        var quoted = false;
        while (!IsEof())
        {
            var c = PeekRune().Value;
            if (c is '\n' or '"' && !quoted) break;
            if (c == '\'') quoted = !quoted;
            else if (!quoted && c is '|' or '}') break;
            NextRune();
        }
        return GetTokenValue(TokenKind.FormatText);
    }

    private TokenValue NextStringToken()
    {
        var c = NextRune();
        switch (c.Value)
        {
            case '\'': return GetTokenValue(TokenKind.Quote);
            case '"': return GetTokenValue(TokenKind.DoubleQuote);
                
            case '\\':
            {
                var c2 = NextRune();
                return GetTokenValue(c2.Value == '{'
                    ? TokenKind.EscapedLeftBrace
                    : TokenKind.EscapedCharacter);
            }

            default:
            {
                while (!IsEof())
                {
                    var c2 = PeekRune();
                    switch (c2.Value)
                    {
                        case '\\' or '"' or '\'':
                            goto outLabel;
                    }
                    NextRune();
                }
                outLabel: return GetTokenValue(TokenKind.StringLiteral);
            }
        }
    }
    
    private bool NextIs(int offset, char c) => _cursorPosition + offset < Source.Length && Source[_cursorPosition + offset] == c;

    private bool NextRuneIf(char c) => NextRuneIf(new Rune(c));
    private bool NextRuneIf(Rune expected)
    {
        if (IsEof()) return false;

        var position = _cursorPosition;
        var actual = NextRune();
        if (actual == expected) return true;
        
        _cursorPosition = position;
        return false;
    }
    private Rune NextRune()
    {
        if (IsEof()) throw new EndOfStreamException();

        var status = Rune.DecodeFromUtf16(Source.AsSpan(_cursorPosition), out var rune, out var charsConsumed);
        if (status != OperationStatus.Done) throw new InvalidDataException($"Invalid UTF-16 sequence at {_cursorPosition}");

        _cursorPosition += charsConsumed;
        return rune;
    }
    private Rune PeekRune()
    {
        if (IsEof()) throw new EndOfStreamException();

        var status = Rune.DecodeFromUtf16(Source.AsSpan(_cursorPosition), out var rune, out _);
        if (status != OperationStatus.Done) throw new InvalidDataException($"Invalid UTF-16 sequence at {_cursorPosition}");

        return rune;
    }
    
    private TokenValue GetTokenValue(TokenKind kind)
    {
        var value = Source[_lastPosition .. _cursorPosition];
        
        var token = new TokenValue(value, kind, _line, _column);
        _lastPosition = _cursorPosition;
        
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            switch (c)
            {
                case '\r':
                {
                    _line++;
                    _column = 0;
                    if (i + 1 < value.Length && value[i + 1] == '\n') i++;
                    break;
                }
                
                case '\n':
                    _line++;
                    _column = 0;
                break;
                
                default: _column++; break;
            }
        }
    
        return token;
    }
    

    internal readonly record struct State(
        int CursorPosition,
        int LastPosition,
        int Line,
        int Column,
        LexerMode Mode,
        bool PendingMarker,
        bool AfterDot,
        int DotLine,
        int DotColumn
    );
    
    public LexCheckpoint SaveCheckpoint()
    {
        return new LexCheckpoint(new State(_cursorPosition, _lastPosition, _line, _column, Mode, _pendingMarker, _afterDot, _dotLine, _dotColumn), this);
    }
    internal void Restore(State state)
    {
        _cursorPosition = state.CursorPosition;
        _lastPosition   = state.LastPosition;
        _line           = state.Line;
        _column         = state.Column;
        Mode            = state.Mode;
        _pendingMarker  = state.PendingMarker;
        _afterDot       = state.AfterDot;
        _dotLine        = state.DotLine;
        _dotColumn      = state.DotColumn;
    }
}

public readonly struct LexCheckpoint
{
    private readonly Lexer _lexer;
    private readonly Lexer.State _state;

    internal LexCheckpoint(Lexer.State state, Lexer lexer)
    {
        _lexer = lexer;
        _state = state;
    }

    public void Restore()
    {
        _lexer.Restore(_state);
    }
}

internal record struct TokenValue(string value, TokenKind kind, int Line, int Column);
