using Tqc.Core;
using Tqc.Diagnostics;
using Tqc.Syntax.Nodes;
using Tqc.Syntax.Nodes.TypeModifiers;

namespace Tqc.Syntax;

public class Parser(DiagnosticBag diagnostics)
{
    /// <summary>The name of the member being typed at the cursor, when a file is parsed for completion.</summary>
    public const string CompletionMarker = Lexer.CompletionMarker;

    private string _path = null!;
    private Lexer _lexer = null!;
    private TokenValue? _peeked;
    private List<TriviaNode> _trivia = [];

    #region Trivia Collections
    /// <summary>Whether a `:` after the expression being parsed belongs to what is around it (see `ParseWhilePart`).</summary>
    private bool _colonIsTaken;

    private readonly TokenKind[] _midDeclarationTrivia = [TokenKind.Comment, TokenKind.LineFeed, TokenKind.Whitespace];
    private readonly TokenKind[] _midDeclarationConservativeTrivia = [TokenKind.Comment, TokenKind.Whitespace];
    private readonly TokenKind[] _midStatementTrivia = [TokenKind.Comment, TokenKind.LineFeed, TokenKind.Whitespace];
    private readonly TokenKind[] _midExpressionTrivia = [TokenKind.Comment, TokenKind.LineFeed, TokenKind.Whitespace];
    private readonly TokenKind[] _midExpressionConservativeTrivia = [TokenKind.Comment, TokenKind.Whitespace];
    #endregion

    /// <summary>
    /// The syntax tree of a file. A syntax error is reported to the diagnostics, and the tree of that file comes out empty:
    /// the parser stops at the first error of a file.
    /// </summary>
    /// <param name="cursor">
    /// The line and column of the user's cursor, to read the file for completion: the member being typed after a `.`
    /// there is read as an identifier named <see cref="Lexer.CompletionMarker"/>, so the rest of the file is read as it is.
    /// </param>
    public SyntaxTree Parse(string path, string source, (int Line, int Column)? cursor = null)
    {
        _path   = path;
        _lexer  = new Lexer(source, path) { Cursor = cursor };
        _peeked = null;
        _trivia = [];

        try { return new SyntaxTree(path, ParseRoot()); }
        catch (SyntaxError error) { diagnostics.ReportError(error); }
        catch (EndOfStreamException) { diagnostics.ReportError(Error(EndOfFile(), "Unexpected end of file")); }

        return new SyntaxTree(path, []);
    }

    public SyntaxNode[] ParseRoot()
    {
        var declarations = new List<SyntaxNode>();
        while (true)
        {
            AdvanceTrivia(_midDeclarationTrivia);
            if (AtEnd()) break;
            
            declarations.Add(ParseDeclaration(
                ScopeAllowedDeclarations.Import
                | ScopeAllowedDeclarations.Attributes
                | ScopeAllowedDeclarations.Field
                | ScopeAllowedDeclarations.Struct
                | ScopeAllowedDeclarations.Typedef
            ));
        }
        return [.. declarations];
    }

    private SyntaxNode ParseDeclaration(ScopeAllowedDeclarations allowedDeclarations)
    {
        if (allowedDeclarations.HasFlag(ScopeAllowedDeclarations.Attributes) && Check(TokenKind.At)) return ParseAttribute();
        
        if (allowedDeclarations.HasFlag(ScopeAllowedDeclarations.Field) && (CheckKeyword("let") || CheckKeyword("const"))) return ParseFieldDeclaration();
        if (allowedDeclarations.HasFlag(ScopeAllowedDeclarations.Field) && CheckKeyword("const")) return ParseFieldDeclaration();
        
        if (allowedDeclarations.HasFlag(ScopeAllowedDeclarations.Import) && CheckKeyword("from")) return parseImportDefinition();
        if (CheckKeyword("func")) return ParseFunctionDeclaration();
        if (allowedDeclarations.HasFlag(ScopeAllowedDeclarations.Struct) && (CheckKeyword("struct") || CheckKeyword("protocol"))) return ParseStructDeclaration();
        if (allowedDeclarations.HasFlag(ScopeAllowedDeclarations.Typedef) && CheckKeyword("typedef")) return ParseTypedefDeclaration();
        
        if (allowedDeclarations.HasFlag(ScopeAllowedDeclarations.Constructor) && CheckKeyword("constructor")) return ParseConstructorDeclaration();
        if (allowedDeclarations.HasFlag(ScopeAllowedDeclarations.Destructor) && CheckKeyword("destructor")) return ParseDestructorDeclaration();
        
        if (allowedDeclarations.HasFlag(ScopeAllowedDeclarations.Case) && CheckKeyword("case")) return ParseCaseDeclaration();
        
        var token = Advance();
        throw Error(token, $"Expected a declaration, found '{token.value}'");
    }

    #region declarations - entities
    private ImportDirectiveNode parseImportDefinition()
    {
        var fromKeyword = ExpectNode("from", "'from' keyword");
        AdvanceTrivia(TokenKind.Whitespace);
        var namespaceIdentifier = ParseCompoundIdentifier();
        AdvanceTrivia(_midDeclarationTrivia);
        var importKeyword = ExpectNode("import", "'import' keyword");
        AdvanceTrivia(TokenKind.Whitespace);

        if (!Check(TokenKind.LeftBrace))
        {
            return new ImportDirectiveNode(
                fromKeyword,
                namespaceIdentifier,
                importKeyword,
                null,
                ConsumeDeclarationsLeadingTrivia()
            );
        }

        var leftBrace = ExpectNode(TokenKind.LeftBrace, "open brace ('{')");
        AdvanceTrivia(_midExpressionTrivia);

        List<(MembersCollectionItemNode node, TokenNode? comma)> items = [];
        while (!AtEnd())
        {
            if (PeekKind() == TokenKind.LeftParenthesis) break;
            var firstIdentifier = ParseSingleIdentifier();
            AdvanceTrivia(_midExpressionTrivia);

            MembersCollectionItemNode item;

            if (CheckKeyword("as"))
            {
                var asKeyword = AdvanceNode();
                AdvanceTrivia(_midExpressionTrivia);
                var identifier = ParseSingleIdentifier();
                item = new MembersCollectionAliasedItemNode(firstIdentifier, asKeyword, identifier);
            }
            else
            {
                item = new MembersCollectionPureItemNode(firstIdentifier);
            }

            AdvanceTrivia(_midExpressionTrivia);

            TokenNode? comma = null;

            if (Check(TokenKind.Comma))
            {
                comma = AdvanceNode();
                AdvanceTrivia(_midExpressionTrivia);
            }

            items.Add((item, comma));

            if (Check(TokenKind.RightBrace)) break;
        }
    
        AdvanceTrivia(_midExpressionTrivia);
        var rightBrace = ExpectNode(TokenKind.RightBrace, "close brace ('}')");
        var imports = new MembersCollectionNode(leftBrace, [.. items], rightBrace);
        
        return new ImportDirectiveNode(
            fromKeyword,
            namespaceIdentifier,
            importKeyword,
            imports, 
            ConsumeDeclarationsLeadingTrivia()
        );
    }
    private FunctionDeclarationNode ParseFunctionDeclaration()
    {
        var funcKeyword = ExpectNode("func", "'func' keyword");
        AdvanceTrivia(TokenKind.Whitespace);
        var nameIdentifier = ParseSingleIdentifier();
        AdvanceTrivia(_midDeclarationTrivia);
        var parameters = ParseParameters();
        var newLine = AdvanceTriviaNoticingLines();

        // `func f(string value)`: a function can end after its signature, with no body (an abstract one). The body is the
        // `{` that comes next, even on another line; anything else on a line of its own is the next declaration.
        ExpressionNode? returnType = null;
        if (!AtEnd() && PeekKind() != TokenKind.LeftBrace && PeekKind() != TokenKind.FatArrow && !newLine && !AtEndOfSignature())
        {
            returnType = ParseExpression();
            AdvanceTriviaNoticingLines();
        }

        ScopeNode? body = null;
        TokenNode? arrow = null;
        ExpressionNode? expression = null;
        if (PeekKind() == TokenKind.FatArrow)
        {
            // `func f(i32 a) i32 => a * 2`
            arrow = AdvanceNode();
            AdvanceTrivia(_midDeclarationTrivia);
            expression = ParseExpression();
        }
        else if (PeekKind() == TokenKind.LeftBrace) body = ParseScope();
        AdvanceTrivia(_midDeclarationTrivia);
        
        return new FunctionDeclarationNode(
            funcKeyword,
            nameIdentifier,
            parameters,
            returnType,
            body,
            arrow,
            expression,
            ConsumeDeclarationsLeadingTrivia()
        );
    }
    /// <summary>The declaration ends here: the end of the file, or of the struct that holds it.</summary>
    private bool AtEndOfSignature() => Peek() is not { } token || token.kind is TokenKind.Semicolon or TokenKind.RightBrace;

    /// <summary>Skips the trivia between the parts of a declaration; true if it went through the end of a line.</summary>
    private bool AdvanceTriviaNoticingLines()
    {
        var crossed = false;
        while (!AtEnd() && _midDeclarationTrivia.Contains(PeekKind()))
        {
            if (!AtEnd() && PeekKind() == TokenKind.LineFeed) crossed = true;
            AdvanceTrivia();
        }

        return crossed;
    }

    private StructDeclarationNode ParseStructDeclaration()
    {
        // A `protocol` is declared like a struct; it is the one that has the keyword `protocol` (see `StructDeclarationNode.IsProtocol`).
        var structKeyword = CheckKeyword("protocol")
            ? ExpectNode("protocol", "'protocol' keyword")
            : ExpectNode("struct", "'struct' keyword");
        
        AdvanceTrivia(TokenKind.Whitespace);
        var nameIdentifier = ParseSingleIdentifier();
        AdvanceTrivia(_midDeclarationTrivia);
        
        ParametersCollectionNode? parameters = null;

        (SyntaxNode, ExpressionNode)? extends = null;
        
        if (Check(TokenKind.LeftParenthesis))
        {
            parameters = ParseParameters();
            AdvanceTrivia(_midDeclarationTrivia);
        }

        if (CheckKeyword("extends"))
        {
            var extendsKeyword = AdvanceNode();
            AdvanceTrivia(_midExpressionTrivia);
            var extendsType = ParseExpression();
            extends = (extendsKeyword, extendsType);
            AdvanceTrivia(_midDeclarationTrivia);
        }
        
        // `implements A, B`: any number of protocols.
        ImplementsClauseNode? implements = null;
        if (CheckKeyword("implements"))
        {
            var implementsKeyword = AdvanceNode();
            AdvanceTrivia(_midExpressionTrivia);

            List<(ExpressionNode, TokenNode?)> protocols = [];
            while (true)
            {
                var protocol = ParseExpression();
                AdvanceTrivia(_midExpressionTrivia);
                TokenNode? comma = null;
                if (Check(TokenKind.Comma))
                {
                    comma = AdvanceNode();
                    AdvanceTrivia(_midExpressionTrivia);
                }

                protocols.Add((protocol, comma));
                if (comma == null) break;
            }

            implements = new ImplementsClauseNode(implementsKeyword, [..protocols]);
            AdvanceTrivia(_midDeclarationTrivia);
        }

        var body = ParseStructContent();
        
        return new StructDeclarationNode(
            structKeyword,
            nameIdentifier,
            parameters,
            extends,
            implements,
            body,
            ConsumeDeclarationsLeadingTrivia()
        );
    }
    private TypedefDeclarationNode ParseTypedefDeclaration()
    {
        var typedefKeyword = ExpectNode("typedef", "'typedef' keyword");

        // `typedef(u32) Name`: the type the entries are stored as.
        (TokenNode, ExpressionNode, TokenNode)? underlyingType = null;
        if (Check(TokenKind.LeftParenthesis))
        {
            var left = AdvanceNode();
            AdvanceTrivia(_midExpressionTrivia);
            var type = ParseExpression();
            AdvanceTrivia(_midExpressionTrivia);
            var right = ExpectNode(TokenKind.RightParenthesis, "close parenthesis (')')");
            underlyingType = (left, type, right);
        }

        AdvanceTrivia(TokenKind.Whitespace);
        var nameIdentifier = ParseSingleIdentifier();
        AdvanceTrivia(_midDeclarationTrivia);
        
        var body = ParseTypedefContent();
        
        return new TypedefDeclarationNode(
            typedefKeyword,
            underlyingType,
            nameIdentifier,
            body,
            ConsumeDeclarationsLeadingTrivia()
        );
    }
    private DeclarationNode ParseFieldDeclaration()
    {
        TokenNode letKeyword;
        ExpressionNode? firstExpression;
        IdentifierExpressionNode? secondExpression = null;
        
        letKeyword = CheckKeyword("const")
            ? ExpectNode("const", "'const' keyword")
            : ExpectNode("let", "'let' keyword");
        AdvanceTrivia(TokenKind.Whitespace);
        
        firstExpression = ParseType(); // not an assignment: in `let x = 1` the `= 1` is the value of the field
        var cp = SaveCheckpoint();
        AdvanceTrivia(_midDeclarationTrivia);

        if (!Check(TokenKind.Equals) && !Check(TokenKind.LeftBrace) && !Check(TokenKind.FatArrow) && !Check(TokenKind.LineFeed))
        {
            secondExpression = ParseSingleIdentifier();
            cp               = SaveCheckpoint();
            AdvanceTrivia(_midDeclarationTrivia);
        }
        
        if (Check(TokenKind.Equals))
        {
           
            var equals = AdvanceNode();
            AdvanceTrivia(_midDeclarationTrivia);
            var value = ParseExpression();
            
            // `let T name = value`: the type is any expression (`*List(T)`, `?i32`, `[]u8`); without it, `name` is the first one.
            if (secondExpression == null && firstExpression is not IdentifierExpressionNode)
                throw Error(Current(), "Expected the name of the field");

            if (secondExpression == null) {
                secondExpression = (IdentifierExpressionNode)firstExpression;
                firstExpression  = null!;
            }

            return new FieldDeclarationNode(
                letKeyword,
                firstExpression,
                secondExpression,
                equals,
                value,
                ConsumeDeclarationsLeadingTrivia()
            );
        }
        
        if (Check(TokenKind.FatArrow))
        {
            // `let name => value` has no type; `let T name => value` does.
            if (secondExpression == null && firstExpression is not IdentifierExpressionNode)
                throw Error(Current(), "Expected the name of the property");
            if (secondExpression == null) {
                secondExpression = (IdentifierExpressionNode)firstExpression;
                firstExpression  = null!;
            }

            return ParsePropertyArrow(letKeyword, firstExpression, secondExpression);
        }

        if (Check(TokenKind.LeftBrace))
        {
            // `let name { ... }` has no type; `let T name { ... }` does.
            if (secondExpression == null && firstExpression is not IdentifierExpressionNode)
                throw Error(Current(), "Expected the name of the property");
            
            if (secondExpression == null) {
                secondExpression = (IdentifierExpressionNode)firstExpression;
                firstExpression  = null!;
            }

            return ParsePropertyBody(letKeyword, firstExpression, secondExpression);
        }
        
        if (secondExpression == null && firstExpression is not IdentifierExpressionNode)
            throw Error(Current(), "Expected the name of the field");

        if (secondExpression == null) {
            secondExpression = (IdentifierExpressionNode)firstExpression;
            firstExpression  = null!;
        }
        
        Rollback(cp);
        return new FieldDeclarationNode(
            letKeyword,
            firstExpression,
            secondExpression,
            null,
            null,
            ConsumeDeclarationsLeadingTrivia()
        );
        
    }
    
    /// <summary>`=> value` or `=> { ... }`: a property that only reads. It is held as one accessor whose keyword is the arrow.</summary>
    private PropertyDeclarationNode ParsePropertyArrow(TokenNode letKeyword, ExpressionNode? type, IdentifierExpressionNode name)
    {
        if (letKeyword.Value == "const")
            throw Error(Current(), "A property cannot be 'const'");

        var arrow = ExpectNode(TokenKind.FatArrow, "'=>'");
        AdvanceTrivia(_midDeclarationTrivia);

        ExpressionNode? value = null;
        ScopeNode? body = null;
        if (Check(TokenKind.LeftBrace)) body = ParseScope();
        else value = ParseExpression();

        var accessor = new PropertyAccessorNode(arrow, null, value, body, _trivia.Dump());
        return new PropertyDeclarationNode(letKeyword, type, name, null, [accessor], null, ConsumeDeclarationsLeadingTrivia());
    }

    /// <summary>`{ get; set }`, one accessor per line or separated by semicolons.</summary>
    private PropertyDeclarationNode ParsePropertyBody(TokenNode letKeyword, ExpressionNode? type, IdentifierExpressionNode name)
    {
        if (letKeyword.Value == "const")
            throw Error(Current(), "A property cannot be 'const'");

        var left = ExpectNode(TokenKind.LeftBrace, "'{'");
        List<PropertyAccessorNode> accessors = [];

        AdvanceTrivia(_midDeclarationTrivia);
        while (true)
        {
            while (Check(TokenKind.Semicolon))
            {
                AdvanceTrivia();
                AdvanceTrivia(_midDeclarationTrivia);
            }

            if (AtEnd() || Check(TokenKind.RightBrace)) break;
            accessors.Add(ParsePropertyAccessor());
            AdvanceTrivia(_midDeclarationTrivia);
        }

        var right = ExpectNode(TokenKind.RightBrace, "'}'");
        return new PropertyDeclarationNode(letKeyword, type, name, left, [..accessors], right, ConsumeDeclarationsLeadingTrivia());
    }

    private PropertyAccessorNode ParsePropertyAccessor()
    {
        if (!CheckKeyword("get") && !CheckKeyword("set"))
            throw Error(Current(), "Expected 'get' or 'set'");

        var keyword = AdvanceNode();
        AdvanceTrivia(_midDeclarationConservativeTrivia);

        TokenNode? equals = null;
        ExpressionNode? function = null;
        ScopeNode? body = null;

        if (Check(TokenKind.FatArrow))
        {
            // `get => value` or `get => { ... }`
            equals = AdvanceNode();
            AdvanceTrivia(_midDeclarationConservativeTrivia);
            if (Check(TokenKind.LeftBrace)) body = ParseScope();
            else function = ParseExpression();
        }
        else if (Check(TokenKind.Equals))
        {
            equals = AdvanceNode();
            AdvanceTrivia(_midDeclarationConservativeTrivia);
            function = ParseExpression();
        }
        else if (Check(TokenKind.LeftBrace))
        {
            body = ParseScope();
        }

        return new PropertyAccessorNode(keyword, equals, function, body, _trivia.Dump());
    }

    private ConstructorDeclarationNode ParseConstructorDeclaration()
    {
        var ctorKeyword = ExpectNode("constructor", "'constructor' keyword");
        AdvanceTrivia(_midDeclarationTrivia);
        
        var parameters = ParseParameters();
        AdvanceTrivia(_midDeclarationTrivia);

        ExpressionNode? returnType = null;
        if (!AtEnd() && PeekKind() != TokenKind.LeftBrace)
        {
            returnType = ParseExpression();
            AdvanceTrivia(_midDeclarationTrivia);
        }

        var body = ParseScope();
        AdvanceTrivia(_midDeclarationTrivia);
        
        return new ConstructorDeclarationNode(
            ctorKeyword,
            parameters,
            returnType,
            body,
            ConsumeDeclarationsLeadingTrivia()
        );
    }
    private DestructorDeclarationNode ParseDestructorDeclaration()
    {
        var dtorKeyword = ExpectNode("destructor", "'destructor' keyword");
        AdvanceTrivia(_midDeclarationTrivia);
        
        var parameters = ParseParameters();
        AdvanceTrivia(_midDeclarationTrivia);

        ExpressionNode? returnType = null;
        if (!AtEnd() && PeekKind() != TokenKind.LeftBrace)
        {
            returnType = ParseExpression();
            AdvanceTrivia(_midDeclarationTrivia);
        }

        var body = ParseScope();
        AdvanceTrivia(_midDeclarationTrivia);
        
        return new DestructorDeclarationNode(
            dtorKeyword,
            parameters,
            returnType,
            body,
            ConsumeDeclarationsLeadingTrivia()
        );
    }

    private TypedefCaseDeclaration ParseCaseDeclaration()
    {
        var caseKeyword = ExpectNode("case", "'case' keyword");
        AdvanceTrivia(_midDeclarationConservativeTrivia);

        if (!AtEnd() && PeekKind() is TokenKind.IntegerNumberLiteral)
        {
            List<(IntegerLiteralExpressionNode, TokenNode?)> items = [];
            while (!AtEnd())
            {
                if (!Check(TokenKind.IntegerNumberLiteral)) throw Error(Current(), "Expected integer number literal");
                var integer = ParseNumber(token => new IntegerLiteralExpressionNode(token));
                AdvanceTrivia(_midExpressionTrivia);
                
                TokenNode? comma = null;
                if (Check(TokenKind.Comma))
                {
                    comma = AdvanceNode();
                    AdvanceTrivia(_midExpressionTrivia);
                }
                
                items.Add((integer, comma));
                if (comma == null) break;
            }

            return new TypedefNumberedCaseDeclaration(
                caseKeyword,
                [.. items],
                ConsumeDeclarationsLeadingTrivia()
            );
        }

        // `case name` or `case name = value`
        var identifier = ParseSingleIdentifier();
        AdvanceTrivia(_midDeclarationTrivia);

        if (Check(TokenKind.Equals))
        {
            var equals = AdvanceNode();
            AdvanceTrivia(_midExpressionTrivia);
            var value = ParseExpression();
            AdvanceTrivia(_midDeclarationTrivia);

            return new TypedefNamedCaseWithValueDeclaration(
                caseKeyword,
                identifier,
                equals,
                value,
                ConsumeDeclarationsLeadingTrivia()
            );
        }

        return new TypedefNamedCaseDeclaration(
            caseKeyword,
            identifier,
            ConsumeDeclarationsLeadingTrivia()
        );
    }
    #endregion
    
    #region declarations - misc

    private AttributeNode ParseAttribute()
    {
        var at = ExpectNode(TokenKind.At, "At ('@')");
        var name = ParseSingleIdentifier();
        ArgumentsCollectionNode? arguments = null;
        if (Check(TokenKind.LeftParenthesis)) arguments = ParseArgumentCollection();

        AdvanceTrivia(_midDeclarationTrivia);
        return new AttributeNode(at, name, arguments);
    }
    private ParametersCollectionNode ParseParameters()
    {
        var leftParameters = ExpectNode(TokenKind.LeftParenthesis, "open parenthesis ('(')");
        AdvanceTrivia(_midDeclarationTrivia);
        List<(ParameterNode, TokenNode?)> parameters = [];
        
        while (!AtEnd())
        {
            if (!AtEnd() && PeekKind() == TokenKind.RightParenthesis) break;

            var type = ParseExpression();
            AdvanceTrivia(_midDeclarationTrivia);
            var name = ParseSingleIdentifier();
            AdvanceTrivia(_midDeclarationTrivia);
            TokenNode? comma = null;
            
            if (!AtEnd() && PeekKind() == TokenKind.Comma)
            {
                comma = AdvanceNode();
                AdvanceTrivia(_midDeclarationTrivia);
            }
            
            parameters.Add((new ParameterNode(type, name), comma));
        }
        
        var rightParameters = ExpectNode(TokenKind.RightParenthesis, "close parenthesis (')')");

        return new ParametersCollectionNode(leftParameters, [..parameters], rightParameters);
    }
    private BlockNode ParseStructContent()
    {
        var content = new List<SyntaxNode>();
        
        var start = ExpectNode(TokenKind.LeftBrace, "'{'");
        AdvanceTrivia(_midDeclarationTrivia);

        while (!AtEnd() && !Check(TokenKind.RightBrace))
        {
            AdvanceTrivia(_midDeclarationTrivia);
            if (AtEnd()) break;
            
            content.Add(ParseDeclaration(
                ScopeAllowedDeclarations.Attributes
                | ScopeAllowedDeclarations.Field
                | ScopeAllowedDeclarations.Constructor
                | ScopeAllowedDeclarations.Destructor
            ));
        }
        AdvanceTrivia(_midDeclarationTrivia);
        
        var end = ExpectNode(TokenKind.RightBrace, "'}'");
        AdvanceTrivia(_midDeclarationTrivia);
        
        return new BlockNode(start, [..content], end);
    }
    private BlockNode ParseTypedefContent()
    {
        var content = new List<SyntaxNode>();
        
        var start = ExpectNode(TokenKind.LeftBrace, "'{'");
        AdvanceTrivia(_midDeclarationTrivia);
        
        while (!AtEnd() && !Check(TokenKind.RightBrace))
        {
            content.Add(ParseDeclaration(
                ScopeAllowedDeclarations.Attributes
                | ScopeAllowedDeclarations.Field
                | ScopeAllowedDeclarations.Case
            ));
        }
        AdvanceTrivia(_midDeclarationTrivia);
        
        var end = ExpectNode(TokenKind.RightBrace, "'}'");
        AdvanceTrivia(_midDeclarationTrivia);
        
        return new BlockNode(start, [..content], end);
    }
    #endregion
    
    private StatementNode ParseStatement()
    {
        StatementNode statement;
        
        // Conditionals
        if (CheckKeyword("if")) statement = ParseIfStatement();
        else if (CheckKeyword("elif")) statement =  ParseElifStatement();
        else if (CheckKeyword("else")) statement = ParseElseStatement();
        
        // Loops
        else if (CheckKeyword("while")) statement = ParseWhileStatement();
        else if (CheckKeyword("for")) statement = ParseForStatement();
        else if (CheckKeyword("break")) statement = ParseBreakStatement();
        else if (CheckKeyword("continue")) statement = ParseContinueStatement();
        
        // Misc
        else if (CheckKeyword("return")) statement =  ParseReturnStatement();
        else if (CheckKeyword("destroy")) statement = ParseDeleteStatement();
        else if (CheckKeyword("defer") || CheckKeyword("errdefer")) statement = ParseDeferStatement();
        else if (CheckKeyword("throw")) statement = ParseThrowStatement();
        else if (Check(TokenKind.LeftBrace)) statement = ParseScope();
        
        else statement = ParseExpressionStatement();
        
        AdvanceTrivia(_midStatementTrivia);
        return statement;
    }

    #region statements - conditionals
    private IfStatementNode ParseIfStatement()
    {
        var ifKeyword = ExpectNode("if", "'if' keyword");
        AdvanceTrivia(TokenKind.Whitespace);
        var condition = ParseExpression();
        AdvanceTrivia(_midDeclarationTrivia);
        var thenBranch = ParseStatement();

        return new IfStatementNode(ifKeyword, condition, thenBranch, []); //ConsumeStatementLeadingTrivia());
    }
    private ElifStatementNode ParseElifStatement()
    {
        var ifKeyword = ExpectNode("elif", "'elif' keyword");
        AdvanceTrivia(TokenKind.Whitespace);
        var condition = ParseExpression();
        AdvanceTrivia(_midDeclarationTrivia);
        var thenBranch = ParseStatement();

        return new ElifStatementNode(ifKeyword, condition, thenBranch, []);  //ConsumeStatementLeadingTrivia());
    }
    private ElseStatementNode ParseElseStatement()
    {
        var ifKeyword = ExpectNode("else", "'else' keyword");
        AdvanceTrivia(_midDeclarationTrivia);
        var thenBranch = ParseStatement();

        return new ElseStatementNode(ifKeyword, thenBranch, []);  //ConsumeStatementLeadingTrivia());
    }
    #endregion

    #region statements - loops
    /// <summary>
    /// `while c s`, `while c : step s`, `while decl : c : step s`: the colons say which parts there are.
    /// A `{` after the last part is the body, as in `if`.
    /// </summary>
    private WhileStatementNode ParseWhileStatement()
    {
        var whileKeyword = ExpectNode("while", "'while' keyword");
        AdvanceTrivia(TokenKind.Whitespace);

        TokenNode? OpenParenthesis = null;
        TokenNode? ClosingParenthesis = null;
        
        if (Check(TokenKind.LeftParenthesis))
        {
            OpenParenthesis = AdvanceNode();
            AdvanceTrivia(TokenKind.Whitespace);
        }

        List<ExpressionNode> parts = [ParseWhilePart()];
        List<TokenNode> colons = [];

        while (parts.Count < 3)
        {
            var cp = SaveCheckpoint();
            AdvanceTrivia(TokenKind.Whitespace);
            if (!Check(TokenKind.Colon))
            {
                Rollback(cp);
                break;
            }

            colons.Add(AdvanceNode());
            AdvanceTrivia(TokenKind.Whitespace);
            parts.Add(ParseWhilePart());
        }
        
        if (OpenParenthesis != null && Check(TokenKind.RightParenthesis))
        {
            ClosingParenthesis = AdvanceNode();
            AdvanceTrivia(TokenKind.Whitespace);
        }

        AdvanceTrivia(_midDeclarationTrivia);
        var body = ParseStatement();

        return parts.Count switch
        {
            1 => new WhileStatementNode(whileKeyword, OpenParenthesis, null, null, parts[0], null, null, ClosingParenthesis, body, []), //ConsumeStatementLeadingTrivia()),
            2 => new WhileStatementNode(whileKeyword, OpenParenthesis, null, null, parts[0], colons[0], parts[1], ClosingParenthesis, body, []), //ConsumeStatementLeadingTrivia()),
            _ => new WhileStatementNode(whileKeyword, OpenParenthesis, parts[0], colons[0], parts[1], colons[1], parts[2], ClosingParenthesis, body, []), //ConsumeStatementLeadingTrivia()),
        };
    }
    /// <summary>
    /// A part of a `while`. A `:` there separates its parts, so a range written as a part has no step unless it is in
    /// parentheses: `while let r = (0..10:2) : ...`.
    /// </summary>
    private ExpressionNode ParseWhilePart()
    {
        var outer = _colonIsTaken;
        _colonIsTaken = true;
        var part = ParseExpression();
        _colonIsTaken = outer;
        return part;
    }

    /// <summary>Parses what is between brackets, parentheses or braces, where a `:` is no longer the one of a `while` around it.</summary>
    private T Enclosed<T>(Func<T> parse)
    {
        var outer = _colonIsTaken;
        _colonIsTaken = false;
        var result = parse();
        _colonIsTaken = outer;
        return result;
    }

    /// <summary>`for item in c s` or `for item, index in c s`; like `while`, it may have parentheses around what is before the body.</summary>
    private ForStatementNode ParseForStatement()
    {
        var forKeyword = ExpectNode("for", "'for' keyword");
        AdvanceTrivia(TokenKind.Whitespace);

        TokenNode? openParenthesis = null;
        TokenNode? closingParenthesis = null;

        if (Check(TokenKind.LeftParenthesis))
        {
            openParenthesis = AdvanceNode();
            AdvanceTrivia(TokenKind.Whitespace);
        }

        var item = ParseSingleIdentifier();
        AdvanceTrivia(TokenKind.Whitespace);

        TokenNode? comma = null;
        IdentifierExpressionNode? index = null;
        if (Check(TokenKind.Comma))
        {
            comma = AdvanceNode();
            AdvanceTrivia(TokenKind.Whitespace);
            index = ParseSingleIdentifier();
            AdvanceTrivia(TokenKind.Whitespace);
        }

        var inKeyword = ExpectNode("in", "'in' after the variable of 'for'");
        AdvanceTrivia(TokenKind.Whitespace);
        var collection = ParseExpression();
        AdvanceTrivia(TokenKind.Whitespace);

        if (openParenthesis != null)
        {
            closingParenthesis = ExpectNode(TokenKind.RightParenthesis, "close parenthesis (')')");
            AdvanceTrivia(TokenKind.Whitespace);
        }

        AdvanceTrivia(_midDeclarationTrivia);
        var body = ParseStatement();

        return new ForStatementNode(
            forKeyword, openParenthesis, item, comma, index, inKeyword, collection, closingParenthesis, body, []);
    }
    private ThrowStatementNode ParseThrowStatement()
    {
        var keyword = ExpectNode("throw", "'throw' keyword");
        AdvanceTrivia(TokenKind.Whitespace);
        var value = ParseExpression();

        return new ThrowStatementNode(keyword, value, ConsumeStatementLeadingTrivia());
    }

    private BreakStatementNode ParseBreakStatement()
    {
        var keyword = ExpectNode("break", "'break' keyword");
        AdvanceTrivia(TokenKind.Whitespace);
        var value = AtEnd() || PeekKind() is TokenKind.LineFeed or TokenKind.Semicolon or TokenKind.RightBrace or TokenKind.Comment or TokenKind.Eof
            ? null
            : ParseExpression();

        return new BreakStatementNode(keyword, value, ConsumeStatementLeadingTrivia());
    }

    private ContinueStatementNode ParseContinueStatement()
    {
        var keyword = ExpectNode("continue", "'continue' keyword");
        return new ContinueStatementNode(keyword, ConsumeStatementLeadingTrivia());
    }
    #endregion

    #region statements - misc
    private ReturnStatementNode ParseReturnStatement()
    {
        var start = ExpectNode("return", "'return' keyword");
        AdvanceTrivia(TokenKind.Whitespace);
        var value = Check(TokenKind.LineFeed) ? null : ParseExpression();
        
        return new ReturnStatementNode(start, value, ConsumeStatementLeadingTrivia());
    }
    /// <summary>`defer s`, `errdefer s` and `errdefer (error) s`: `s` is a statement, usually a block.</summary>
    private DeferStatementNode ParseDeferStatement()
    {
        var errorOnly = CheckKeyword("errdefer");
        var keyword = ExpectNode(errorOnly ? "errdefer" : "defer", "'defer' or 'errdefer' keyword");
        AdvanceTrivia(_midDeclarationTrivia);

        TokenNode? leftParenthesis = null, rightParenthesis = null;
        IdentifierExpressionNode? error = null;
        if (errorOnly && Check(TokenKind.LeftParenthesis))
        {
            leftParenthesis = AdvanceNode();
            AdvanceTrivia(_midExpressionTrivia);
            error = ParseSingleIdentifier();
            AdvanceTrivia(_midExpressionTrivia);
            rightParenthesis = ExpectNode(TokenKind.RightParenthesis, "')' after the name of the error");
            AdvanceTrivia(_midDeclarationTrivia);
        }

        var statement = ParseStatement();
        return new DeferStatementNode(keyword, leftParenthesis, error, rightParenthesis, statement, []);
    }

    private DeleteStatementNode ParseDeleteStatement()
    {
        var keyword = ExpectNode("destroy", "'destroy' keyword");
        AdvanceTrivia(TokenKind.Whitespace);
        var value = ParseExpression();

        return new DeleteStatementNode(keyword, value, ConsumeStatementLeadingTrivia());
    }
    /// <summary>`{ ... }`. As a statement, nothing else is on its last line; in an expression (`catch`), what comes after is the expression's.</summary>
    private ScopeNode ParseScope() => ParseScope(isStatement: true);

    private ScopeNode ParseScope(bool isStatement)
    {
        var content = new List<StatementNode>();
        
        var start = ExpectNode(TokenKind.LeftBrace, "'{'");
        while (!AtEnd())
        {
            AdvanceTrivia(_midStatementTrivia);
            if (Check(TokenKind.RightBrace)) break;
            
            content.Add(ParseStatement());
        }
        var end = ExpectNode(TokenKind.RightBrace, "'}'");
        
        return new ScopeNode(start, [..content], end, isStatement ? ConsumeStatementLeadingTrivia() : []);
    }
    private ExpressionStatementNode ParseExpressionStatement()
    {
        var exp = ParseExpression();
        var trivia = ConsumeStatementLeadingTrivia();
        return new ExpressionStatementNode(exp, trivia);
    }
    #endregion
    
    private ExpressionNode ParseExpression() => ParseAssignment();
    private ExpressionNode ParseType() => ParseAdditive();

    /// <summary>`a ?? b`: two adjacent question marks (a `?` before a type is also one), right associative, below `==`.</summary>
    private ExpressionNode ParseCoalesce()
    {
        var left = ParseEquality();

        var cp = SaveCheckpoint();
        AdvanceTrivia(_midExpressionTrivia);

        if (Check(TokenKind.QuestionMark))
        {
            var first = AdvanceNode();
            if (Check(TokenKind.QuestionMark))
            {
                AdvanceNode();
                var op = new TokenNode(first.Trivia, "??", TokenKind.Coalesce, first.Line, first.Column);
                AdvanceTrivia(_midExpressionTrivia);
                var right = ParseCoalesce();
                return new BinaryExpressionNode(left, op, right);
            }
        }

        Rollback(cp);
        return left;
    }

    /// <summary>
    /// `a..b`, `..b` and `a..*`, with an optional `:step`: below every operator but the assignments, so `0..n - 1` ends at
    /// `n - 1`. The `..` is on the line where the start ends.
    /// </summary>
    private ExpressionNode ParseRange()
    {
        ExpressionNode? from = null;

        if (!Check(TokenKind.DotDot))
        {
            from = ParseCoalesce();

            var cp = SaveCheckpoint();
            AdvanceTrivia(_midExpressionConservativeTrivia);
            if (!Check(TokenKind.DotDot))
            {
                Rollback(cp);
                return from;
            }
        }

        // The end is on the same line, so a range that lacks it does not take what is on the next one.
        var dots = AdvanceNode();
        AdvanceTrivia(_midExpressionConservativeTrivia);

        ExpressionNode? to = null;
        TokenNode? star = null;
        if (Check(TokenKind.Star))
        {
            if (from == null) throw Error(Current(), "A range needs a start or an end: write '..end' or 'start..*'");
            star = AdvanceNode();
        }
        else to = ParseCoalesce();

        TokenNode? colon = null;
        ExpressionNode? step = null;
        if (!_colonIsTaken)
        {
            var cp = SaveCheckpoint();
            AdvanceTrivia(_midExpressionConservativeTrivia);
            if (Check(TokenKind.Colon))
            {
                colon = AdvanceNode();
                AdvanceTrivia(_midExpressionTrivia);
                step = ParseCoalesce();
            }
            else Rollback(cp);
        }

        return new RangeExpressionNode(from, dots, to, star, colon, step);
    }

    /// <summary>
    /// `c ? a : b`, below the range and above the assignments. The middle is a whole expression up to the `:` (so `a ? b ? c : d : e` is
    /// `a ? (b ? c : d) : e`), and the end is another ternary, so `a ? b : c ? d : e` is `a ? b : (c ? d : e)`. The `?` is on the line
    /// where the condition ends; the other parts can go to the next lines. The `:` of a range inside the middle is not a step.
    /// </summary>
    /// <summary>`a or b`, left associative, below `and` and above the ternary.</summary>
    private ExpressionNode ParseOr() => ParseLogicalLevel("or", ParseAnd);

    /// <summary>`a and b`, left associative, below the comparisons.</summary>
    private ExpressionNode ParseAnd() => ParseLogicalLevel("and", ParseRange);

    /// <summary>`operand (word operand)*`; the word is on the line where the left side ends, the right side can be on the next one.</summary>
    private ExpressionNode ParseLogicalLevel(string word, Func<ExpressionNode> operand)
    {
        var left = operand();

        while (true)
        {
            var cp = SaveCheckpoint();
            AdvanceTrivia(_midExpressionConservativeTrivia);
            if (!CheckKeyword(word))
            {
                Rollback(cp);
                break;
            }

            var op = AdvanceNode();
            AdvanceTrivia(_midExpressionTrivia);
            left = new LogicalExpressionNode(left, op, operand());
        }

        return left;
    }

    private ExpressionNode ParseTernary()
    {
        var condition = ParseOr();

        var cp = SaveCheckpoint();
        AdvanceTrivia(_midExpressionConservativeTrivia);
        if (!Check(TokenKind.QuestionMark))
        {
            Rollback(cp);
            return condition;
        }

        var question = AdvanceNode();
        AdvanceTrivia(_midExpressionTrivia);

        var taken = _colonIsTaken;
        _colonIsTaken = true;
        ExpressionNode then;
        try { then = ParseAssignment(); }
        finally { _colonIsTaken = taken; }

        AdvanceTrivia(_midExpressionTrivia);
        var colon = ExpectNode(TokenKind.Colon, "':' of the conditional expression");
        AdvanceTrivia(_midExpressionTrivia);
        var otherwise = ParseTernary();

        return new TernaryExpressionNode(condition, question, then, colon, otherwise);
    }

    private ExpressionNode ParseAssignment()
    {
        var left = ParseTernary();
        var cp = SaveCheckpoint();
        AdvanceTrivia(_midExpressionTrivia);
        
        if (Peek() is { } tok && IsAssignOp(tok.kind))
        {
            var op = AdvanceNode();
            AdvanceTrivia(_midExpressionTrivia);
            var right = ParseAssignment();
            return new AssignmentExpressionNode(left, op, right);
        }
        Rollback(cp);
        
        return left;
    }

    private ExpressionNode ParseEquality()
    {
        var left = ParseRelational();

        // The checkpoint is taken before each operator: when there is none, the trivia read looking for it is given back.
        while (true)
        {
            var cp = SaveCheckpoint();
            AdvanceTrivia(_midExpressionTrivia);

            // `value is Type` and `value is Type name`, at the level of `==`.
            if (CheckKeyword("is"))
            {
                var isKeyword = AdvanceNode();
                AdvanceTrivia(_midExpressionTrivia);
                var not = CheckKeyword("not") ? AdvanceNode() : null;
                if (not != null) AdvanceTrivia(_midExpressionTrivia);
                var type = ParseType();

                IdentifierExpressionNode? binding = null;
                var afterType = SaveCheckpoint();
                AdvanceTrivia(_midDeclarationConservativeTrivia); // on the same line: the next line is another statement
                if (Peek() is { kind: TokenKind.Identifier } named && !_notATypeAfterBracket.Contains(named.value)) binding = ParseSingleIdentifier();
                else Rollback(afterType);

                left = new IsExpressionNode(left, isKeyword, not, type, binding);
                continue;
            }

            if (AtEnd() || PeekKind() is not (
                TokenKind.EqualsEquals or TokenKind.ExactEquals 
                or TokenKind.NotEqualsEquals or TokenKind.NotExactEquals))
            {
                Rollback(cp);
                break;
            }

            var op = AdvanceNode();
            AdvanceTrivia(_midExpressionTrivia);
            var right = ParseRelational();
            left = new BinaryExpressionNode(left, op, right);
        }

        return left;
    }

    private ExpressionNode ParseRelational()
    {
        var left = ParseAdditive();

        // The checkpoint is taken before each operator: when there is none, the trivia read looking for it is given back.
        while (true)
        {
            var cp = SaveCheckpoint();
            AdvanceTrivia(_midExpressionTrivia);

            if (AtEnd() || PeekKind() is not (
                TokenKind.LeftAngle or TokenKind.RightAngle
                or TokenKind.LessEqual or TokenKind.GreaterEqual))
            {
                Rollback(cp);
                break;
            }

            var op = AdvanceNode();
            AdvanceTrivia(_midExpressionTrivia);
            var right = ParseAdditive();
            left = new BinaryExpressionNode(left, op, right);
        }

        return left;
    }

    /// <summary>
    /// A level of left associative binary operators: `operand (op operand)*`. The checkpoint is taken before each operator: when there
    /// is none, the trivia read looking for it is given back.
    /// </summary>
    private ExpressionNode ParseBinaryLevel(Func<ExpressionNode> operand, params TokenKind[] operators)
    {
        var left = operand();

        while (true)
        {
            var cp = SaveCheckpoint();
            AdvanceTrivia(_midExpressionTrivia);

            if (AtEnd() || !operators.Contains(PeekKind()))
            {
                Rollback(cp);
                break;
            }

            var op = AdvanceNode();
            AdvanceTrivia(_midExpressionTrivia);
            left = new BinaryExpressionNode(left, op, operand());
        }

        return left;
    }

    // Bitwise operators, above `**` and below the prefix operators. From the loosest: `⋎`, `⊕`, `⋏`, the shifts (the tightest).
    // The order, from the loosest: comparisons, `+ -`, `* / %`, `**`, `⋎`, `⊕`, `⋏`, the shifts.
    private ExpressionNode ParseBitwiseOr() => ParseBinaryLevel(ParseBitwiseXor, TokenKind.BitwiseOr);
    private ExpressionNode ParseBitwiseXor() => ParseBinaryLevel(ParseBitwiseAnd, TokenKind.BitwiseXor);
    private ExpressionNode ParseBitwiseAnd() => ParseBinaryLevel(ParseShift, TokenKind.BitwiseAnd);

    private ExpressionNode ParseShift() => ParseBinaryLevel(
        ParsePrefix, TokenKind.BitShiftLeft, TokenKind.BitShiftRight, TokenKind.BitShiftLeftWrap, TokenKind.BitShiftRightWrap);

    private ExpressionNode ParseAdditive()
    {
        var left = ParseMultiplicative();

        // The checkpoint is taken before each operator: when there is none, the trivia read looking for it is given back.
        while (true)
        {
            var cp = SaveCheckpoint();
            AdvanceTrivia(_midExpressionTrivia);

            if (AtEnd() || PeekKind() is not (
                TokenKind.Plus or TokenKind.Minus 
                or TokenKind.AddWrap or TokenKind.SubWrap 
                or TokenKind.AddOnBounds or TokenKind.SubOnBounds))
            {
                Rollback(cp);
                break;
            }

            var op = AdvanceNode();
            AdvanceTrivia(_midExpressionTrivia);
            var right = ParseMultiplicative();
            left = new BinaryExpressionNode(left, op, right);
        }

        return left;
    }

    private ExpressionNode ParseMultiplicative()
    {
        var left = ParsePower();

        // The checkpoint is taken before each operator: when there is none, the trivia read looking for it is given back.
        while (true)
        {
            var cp = SaveCheckpoint();
            AdvanceTrivia(_midExpressionTrivia);

            if (AtEnd() || PeekKind() is not (
                TokenKind.Star or TokenKind.Slash or TokenKind.Rest
                or TokenKind.MulWrap or TokenKind.MulOnBounds
                or TokenKind.DivFloor or TokenKind.DivCeil))
            {
                Rollback(cp);
                break;
            }

            var op = AdvanceNode();
            AdvanceTrivia(_midExpressionTrivia);
            var right = ParsePower();
            left = new BinaryExpressionNode(left, op, right);
        }

        return left;
    }

    /// <summary>
    /// `a ** b`: power, above `*`, and `a ** b ** c` is `a ** (b ** c)`. It is two adjacent stars, because the lexer cannot
    /// tell it from `**T` (a reference to a reference) and the parser can: after an operand it is an operator.
    /// </summary>
    private ExpressionNode ParsePower()
    {
        var left = ParseBitwiseOr();

        var cp = SaveCheckpoint();
        AdvanceTrivia(_midExpressionTrivia);

        if (Check(TokenKind.Star))
        {
            var first = AdvanceNode();

            // Adjacent, with nothing between: `a * *b` is not a power. `**%` and `**|` are `*` followed by `*%` and `*|`.
            if (Check(TokenKind.Star) || Check(TokenKind.MulWrap) || Check(TokenKind.MulOnBounds))
            {
                var (text, kind) = PeekKind() switch
                {
                    TokenKind.MulWrap => ("**%", TokenKind.PowerWrap),
                    TokenKind.MulOnBounds => ("**|", TokenKind.PowerOnBounds),
                    _ => ("**", TokenKind.Power),
                };

                var second = AdvanceNode();
                var op = new TokenNode(first.Trivia, text, kind, first.Line, first.Column);
                AdvanceTrivia(_midExpressionTrivia);
                var right = ParsePower();
                return new BinaryExpressionNode(left, op, right);
            }
        }

        Rollback(cp);
        return left;
    }

    /// <summary>
    /// `match v { case 1, 2 => a   case 3 => { ... }   default => b }`: the arms are tried in order; `default` is the one that fits when
    /// no other does. An arm is an expression or a block.
    /// </summary>
    private MatchExpressionNode ParseMatchExpression()
    {
        var keyword = ExpectNode("match", "'match' keyword");
        AdvanceTrivia(_midExpressionConservativeTrivia);
        var subject = ParseExpression();
        AdvanceTrivia(_midExpressionTrivia);
        var leftBrace = ExpectNode(TokenKind.LeftBrace, "'{' that opens the arms of 'match'");
        AdvanceTrivia(_midDeclarationTrivia);

        List<MatchArmNode> arms = [];
        while (!AtEnd() && !Check(TokenKind.RightBrace))
        {
            TokenNode armKeyword;
            TokenNode? binding = null;
            List<(ExpressionNode, TokenNode?)> patterns = [];

            if (CheckKeyword("default"))
            {
                armKeyword = ExpectNode("default", "'default' keyword");
                AdvanceTrivia(_midExpressionTrivia);
            }
            else
            {
                armKeyword = ExpectNode("case", "'case' or 'default'");
                AdvanceTrivia(_midExpressionTrivia);

                while (true)
                {
                    var pattern = Enclosed(ParseExpression);
                    AdvanceTrivia(_midExpressionTrivia);

                    // `case Foo f`: the value, as a `Foo`, is called `f` in the arm.
                    if (PeekKind() == TokenKind.Identifier)
                    {
                        binding = AdvanceNode();
                        AdvanceTrivia(_midExpressionTrivia);
                        patterns.Add((pattern, null));
                        break;
                    }

                    TokenNode? comma = null;
                    if (Check(TokenKind.Comma))
                    {
                        comma = AdvanceNode();
                        AdvanceTrivia(_midExpressionTrivia);
                    }

                    patterns.Add((pattern, comma));
                    if (comma == null) break;
                }
            }

            var arrow = ExpectNode(TokenKind.FatArrow, "'=>' after the pattern of the arm");
            AdvanceTrivia(_midExpressionTrivia);

            SyntaxNode body = Enclosed<SyntaxNode>(() => Check(TokenKind.LeftBrace) ? ParseScope() : ParseExpression());
            AdvanceTrivia(_midDeclarationTrivia);
            if (Check(TokenKind.Semicolon)) AdvanceTrivia(TokenKind.Semicolon, TokenKind.LineFeed, TokenKind.Whitespace, TokenKind.Comment);

            arms.Add(new MatchArmNode(armKeyword, [..patterns], binding, arrow, body));
        }

        var rightBrace = ExpectNode(TokenKind.RightBrace, "'}' that closes 'match'");
        return new MatchExpressionNode(keyword, subject, leftBrace, [..arms], rightBrace);
    }

    private ExpressionNode ParsePrefix()
    {
        if (CheckKeyword("match")) return ParseMatchExpression();

        // `try f()`: the value of a `!T`, or the error returned from the function.
        if (CheckKeyword("try"))
        {
            var keyword = AdvanceNode();
            AdvanceTrivia(_midExpressionTrivia);
            return new UnaryPrefixExpressionNode(keyword, ParsePrefix());
        }

        switch (PeekKind())
        {
            case TokenKind.Star:
            {
                var starNode = AdvanceNode();
                var type = ParsePrefix();
                return new ReferenceTypeModifierNode(starNode, type);
            }
            
            // `&x`: the slice that refers to the array `x`.
            case TokenKind.Ampersand:
            {
                var ampersand = AdvanceNode();
                return new AddressOfExpressionNode(ampersand, ParsePrefix());
            }

            case TokenKind.LeftBracket:
            {
                var leftBracket = AdvanceNode();
                AdvanceTrivia(_midExpressionTrivia);

                // `[a, b]` is an array literal; `[]T` is a slice type.
                if (!Check(TokenKind.RightBracket))
                {
                    var elements = ParseCommaSeparatedExpressionCollection(TokenKind.RightBracket);
                    AdvanceTrivia(_midExpressionTrivia);
                    var close = ExpectNode(TokenKind.RightBracket, "close bracket (']')");

                    // `[5]int`: one element, no comma, and a type right after the bracket (with no space: `[a] * b` is a product).
                    if (elements is [{ Item2: null } size]
                        && (!AtEnd() && PeekKind() is TokenKind.LeftBracket or TokenKind.Star
                            || (Peek() is { kind: TokenKind.Identifier } word && !_notATypeAfterBracket.Contains(word.value))
                            || NullableTypeFollows()))
                        return new ArrayTypeModifierNode(leftBracket, size.Item1, close, ParsePrefix());

                    return new ArrayLiteralExpressionNode(leftBracket, [..elements], close);
                }

                var rightBracket = ExpectNode(TokenKind.RightBracket, "Right bracket (']')");
                var type = ParsePrefix();
                return new SliceTypeModifierNode(leftBracket, rightBracket, type);
            }

            // `!` and `?` are also the types `Failable(T)` and `Nullable(T)`: the binder tells them apart by the operand.
            case TokenKind.Bang
                or TokenKind.QuestionMark
                or TokenKind.Minus
                or TokenKind.Increment
                or TokenKind.Decrement
                or TokenKind.Tilde:
            {
                var op = AdvanceNode();
                var operand = ParsePrefix();
                return new UnaryPrefixExpressionNode(op, operand);
            }
        }
        
        return ParsePostfix();
    }

    /// <summary>
    /// `[5]?T` and `[5]!T`: a `?` or `!` right after the bracket, with a type right after it. A `?` alone after `]` is the one of a conditional
    /// (`[a] ? b : c`), which has a space before it, or something that is not a type after it.
    /// </summary>
    private bool NullableTypeFollows()
    {
        if (AtEnd() || PeekKind() is not (TokenKind.QuestionMark or TokenKind.Bang)) return false;

        var cp = SaveCheckpoint();
        try
        {
            AdvanceNode();
            return !AtEnd() && (PeekKind() is TokenKind.LeftBracket or TokenKind.Star or TokenKind.QuestionMark or TokenKind.Bang
                                || (Peek() is { kind: TokenKind.Identifier } word && !_notATypeAfterBracket.Contains(word.value)));
        }
        finally { Rollback(cp); }
    }

    private ExpressionNode ParsePostfix()
    {
        var expr = ParsePrimary();
        
        while (true)
        {
            var cp = SaveCheckpoint();
            AdvanceTrivia(_midExpressionTrivia);
            
            if (Check(TokenKind.LeftParenthesis))
            {
                var args = ParseArgumentCollection();
                expr = new CallExpressionNode(expr, args);
                
                continue;
            }
            
            if (Check(TokenKind.LeftBracket))
            {
                var leftBracket = ExpectNode(TokenKind.LeftBracket, "open bracket ('[')");
                AdvanceTrivia(_midExpressionTrivia);
                var args = ParseIndexArguments();
                AdvanceTrivia(_midExpressionTrivia);
                var rightBracket = ExpectNode(TokenKind.RightBracket, "close bracket (']')");
                expr = new IndexExpressionNode(expr, new IndexCollectionNode(leftBracket, [..args], rightBracket));
                
                continue;
            }
            
            if (Check(TokenKind.Dot))
            {
                var dot = AdvanceNode();
                AdvanceTrivia(_midExpressionTrivia);
                var member = ParseSingleIdentifier();
                expr = new MemberAccessExpressionNode(expr, dot, member);
                
                continue;
            }
            
            // `x catch { ... }`, `x catch(error) { ... }`: the block runs if the `!T` has an error.
            if (CheckKeyword("catch"))
            {
                expr = ParseCatch(expr);

                break;
            }

            // `x.?`: the same as `x.unwrap()`.
            if (Check(TokenKind.DotQuestion))
            {
                var unwrap = AdvanceNode();
                expr = new UnaryPostfixExpressionNode(expr, unwrap);

                continue;
            }

            // `x!`: the same as `x.ignored()`.
            if (Check(TokenKind.Bang))
            {
                var bang = AdvanceNode();
                expr = new UnaryPostfixExpressionNode(expr, bang);

                continue;
            }

            if (Peek() is { kind: TokenKind.Increment or TokenKind.Decrement } postOp)
            {
                var op = AdvanceNode();
                expr = new UnaryPostfixExpressionNode(expr, op);
                
                break;
            }
            
            if (CheckKeyword("as"))
            {
                var op = AdvanceNode();
                AdvanceTrivia(_midExpressionTrivia);
                // Only the type: what follows is an operator of the whole (`a as u16 << 6` is `(a as u16) << 6`, `a as i64 .. b` starts at `a as i64`).
                var operand = ParsePrefix();
                expr = new ConversionExpressionNode(expr, op, operand);
                
                break;
            }

            Rollback(cp);
            break;
        }
        
        return expr;
    }

    private CatchExpressionNode ParseCatch(ExpressionNode value)
    {
        var keyword = ExpectNode("catch", "'catch' keyword");
        AdvanceTrivia(_midExpressionTrivia);

        TokenNode? leftParenthesis = null, rightParenthesis = null;
        IdentifierExpressionNode? error = null;

        // `catch (name) { ... }` names the error; `catch (a + b)` and `catch (name)` with no block after it are the expression that is the value.
        if (Check(TokenKind.LeftParenthesis))
        {
            var checkpoint = SaveCheckpoint();
            var pending = _trivia.ToArray();
            var named = false;
            try
            {
                var open = AdvanceNode();
                AdvanceTrivia(_midExpressionTrivia);
                var candidate = ParseSingleIdentifier();
                AdvanceTrivia(_midExpressionTrivia);
                if (Check(TokenKind.RightParenthesis))
                {
                    var close = AdvanceNode();
                    AdvanceTrivia(_midExpressionTrivia);
                    if (Check(TokenKind.LeftBrace)) (leftParenthesis, error, rightParenthesis, named) = (open, candidate, close, true);
                }
            }
            catch (SyntaxError) { }

            if (!named)
            {
                // The tokens read took the trivia with them (`Rollback` would cut it short), so it is put back as it was.
                _peeked = checkpoint.Item2;
                checkpoint.Item3.Restore();
                _trivia.Clear();
                _trivia.AddRange(pending);
            }
        }

        // `catch <expression>`: the value of the `catch` when there is an error.
        if (error == null && !Check(TokenKind.LeftBrace))
            return new CatchExpressionNode(value, keyword, null, null, null, null) { Fallback = ParseTernary() };

        var body = Enclosed(() => ParseScope(isStatement: false));
        return new CatchExpressionNode(value, keyword, leftParenthesis, error, rightParenthesis, body);
    }

    private ExpressionNode ParsePrimary()
    {
        if (CheckKeyword("let") || CheckKeyword("const"))
        {
            TokenNode letKeyword;
            ExpressionNode? firstExpression;
            IdentifierExpressionNode? secondExpression = null;
        
            letKeyword = CheckKeyword("const")
                ? ExpectNode("const", "'const' keyword")
                : ExpectNode("let", "'let' keyword");
            AdvanceTrivia(TokenKind.Whitespace);
        
            firstExpression = ParseType();
            var cp = SaveCheckpoint();
            AdvanceTrivia(_midDeclarationTrivia);
            
            if (!Check(TokenKind.Equals) && !Check(TokenKind.LineFeed))
            {
                secondExpression = ParseSingleIdentifier();
                //AdvanceTrivia(_midDeclarationTrivia);
            }
            else Rollback(cp);
            
            if (secondExpression == null && firstExpression is not IdentifierExpressionNode)
                throw Error(Current(), "Expected the name of the variable");
            
            if (secondExpression == null) {
                secondExpression = (IdentifierExpressionNode)firstExpression;
                firstExpression  = null!;
            }

            return new LocalExpressionNode(letKeyword, firstExpression, secondExpression);
        }

        if (CheckKeyword("new"))
        {
            var keyword = AdvanceNode();
            AdvanceTrivia(_midExpressionConservativeTrivia);

            // `new()`: the type is the one the place that takes the value expects.
            if (Check(TokenKind.LeftParenthesis))
                return new NewExpressionNode(keyword, null, ParseArgumentCollection());
            
            var expr = ParseCoalesce();
            var cp = SaveCheckpoint();

            if (Check(TokenKind.LeftParenthesis))
                return new NewExpressionNode(keyword, expr, ParseArgumentCollection());

            if (expr is CallExpressionNode callExpr)
            {
                Rollback(cp);
                return new NewExpressionNode(keyword, callExpr.Callee, callExpr.Arguments);
            }
            
            throw Error(Current(), "Expected '(' after the type of 'new'");
        }
        
        if (PeekKind() is TokenKind.IntegerNumberLiteral)
            return ParseNumber(token => new IntegerLiteralExpressionNode(token));
        
        if (PeekKind() is TokenKind.FloatingNumberLiteral)
            return ParseNumber(token => new DecimalLiteralExpressionNode(token));
            
        if (Check(TokenKind.Identifier))
            return ParseSingleIdentifier();
        
        if (Check(TokenKind.LeftParenthesis))
        {
            var open = ExpectNode(TokenKind.LeftParenthesis, "open parenthesis ('(')");
            AdvanceTrivia(_midExpressionTrivia);
            var expr = Enclosed(ParseExpression);
            AdvanceTrivia(_midExpressionTrivia);
            var close = ExpectNode(TokenKind.RightParenthesis, "close parenthesis (')')");
            return new ParenthesisExpressionNode(open, expr, close);
        }

        if (Check(TokenKind.DoubleQuote)) return ParseStringExpression();
        if (Check(TokenKind.Quote)) return ParseCharacter();
        
        if (Peek() is { } bad)
            throw Error(bad, bad.kind == TokenKind.LineFeed
                ? "Expected an expression, found the end of the line"
                : $"Expected an expression, found '{bad.value}'");
        throw Error(EndOfFile(), "Expected an expression, found the end of the file");
    }

    /// <summary>A number the lexer accepts may still have no value: `0x`, a decimal too big for `decimal`...</summary>
    private T ParseNumber<T>(Func<TokenNode, T> create) where T : ExpressionNode
    {
        var token = Current();
        var node = AdvanceNode();
        try { return create(node); }
        catch (Exception exception) when (exception is FormatException or OverflowException)
        {
            throw Error(token, $"Invalid number '{token.value}'");
        }
    }

    /// <summary>
    /// A string, and the ones on the lines that follow it (a line break is needed; comments and blank lines do not stop it): they are
    /// one string whose lines are the strings. What comes after the last one is not touched.
    /// </summary>
    private StringExpressionNode ParseStringExpression()
    {
        var first = ParseSingleString();
        List<StringExpressionNode> following = [];

        while (true)
        {
            var checkpoint = SaveCheckpoint();
            var lineBreak = false;

            while (!AtEnd() && PeekKind() is TokenKind.Whitespace or TokenKind.Comment or TokenKind.LineFeed)
            {
                if (PeekKind() == TokenKind.LineFeed) lineBreak = true;
                AdvanceTrivia();
            }

            if (lineBreak && Check(TokenKind.DoubleQuote)) following.Add(ParseSingleString());
            else
            {
                Rollback(checkpoint);
                break;
            }
        }

        return following.Count == 0 ? first : first with { Following = [.. following] };
    }

    /// <summary>`'a'`: a single codepoint, written as it is or as an escape (`\n`, `\'`, `\u{1F600}`...).</summary>
    private CharacterExpressionNode ParseCharacter()
    {
        var oldMode = _lexer.Mode;
        _lexer.Mode = Lexer.LexerMode.String;

        var openToken = Current();
        var open = ExpectNode(TokenKind.Quote, "single quote (''')");

        List<TokenNode> content = [];
        var codePoints = new List<int>();

        // `'''`: a single quote needs no escape here either (an empty `''` is not a character, so the quote that comes first is the one inside).
        if (Check(TokenKind.Quote))
        {
            content.Add(AdvanceNode());
            codePoints.Add('\'');
        }

        while (!AtEnd() && !Check(TokenKind.Quote) && !Check(TokenKind.LineFeed) && !Check(TokenKind.DoubleQuote))
        {
            var token = Current();

            if (Check(TokenKind.StringLiteral))
            {
                var node = AdvanceNode();
                content.Add(node);
                foreach (var rune in node.Value.EnumerateRunes()) codePoints.Add(rune.Value);
            }
            else if (Check(TokenKind.EscapedCharacter))
            {
                var node = AdvanceNode();
                content.Add(node);

                if (node.Value == "\\u")
                {
                    // `\u{1F600}`: the digits are the text up to the next quote.
                    if (!Check(TokenKind.StringLiteral) || !Current().value.StartsWith('{') || !Current().value.EndsWith('}'))
                        throw Error(token, "Expected the hexadecimal digits of the codepoint between braces after '\\u', as in '\\u{1F600}'");

                    var digitsNode = AdvanceNode();
                    content.Add(digitsNode);
                    var digits = digitsNode.Value[1..^1];

                    if (!int.TryParse(digits, System.Globalization.NumberStyles.AllowHexSpecifier, null, out var value) || !System.Text.Rune.IsValid(value))
                        throw Error(token, $"'{digits}' is not a valid Unicode codepoint");
                    codePoints.Add(value);
                }
                else
                {
                    var escape = new StringCharacterLiteralNode(node);
                    if (!escape.IsKnownEscape) throw Error(token, $"Unknown escape sequence '{token.value}'");
                    codePoints.Add(escape.GetCharacterLiteralValue());
                }
            }
            else throw Error(Current(), $"Unexpected '{Current().value}' inside a character");
        }

        if (AtEnd() || !Check(TokenKind.Quote)) throw Error(openToken, "This character is not closed: expected ''' before the end of the line");
        if (codePoints.Count != 1) throw Error(openToken, codePoints.Count == 0 ? "A character needs one codepoint between the quotes" : "A character holds only one codepoint; use a string for more");

        var close = ExpectNode(TokenKind.Quote, "single quote (''')");
        _lexer.Mode = oldMode;
        return new CharacterExpressionNode(open, [.. content], close, codePoints[0]);
    }

    private StringExpressionNode ParseSingleString()
    {
        var oldMode = _lexer.Mode;
        _lexer.Mode = Lexer.LexerMode.String;
        
        List<StringContentNode> content = [];
        
        var openToken = Current();
        var open = ExpectNode(TokenKind.DoubleQuote, "double quotes ('\"')");
        while (!AtEnd() && !Check(TokenKind.DoubleQuote) && !Check(TokenKind.LineFeed))
        {
            if (Check(TokenKind.StringLiteral)) content.Add(new StringLiteralNode(AdvanceNode()));
            // A single quote needs no escape inside a string (`"it's"`).
            else if (Check(TokenKind.Quote)) content.Add(new StringLiteralNode(AdvanceNode()));
            else if (Check(TokenKind.EscapedCharacter))
            {
                var token = Current();
                var character = new StringCharacterLiteralNode(AdvanceNode());
                if (!character.IsKnownEscape) throw Error(token, $"Unknown escape sequence '{token.value}'");
                content.Add(character);
            }
            
            else if (Check(TokenKind.EscapedLeftBrace))
            {
                // What is inside `\{ }` is an expression, not text of the string: the lexer reads it as code.
                var leftBrace = AdvanceNode();
                _lexer.Mode = Lexer.LexerMode.Normal;
                AdvanceTrivia(_midExpressionTrivia);
                var exp = Enclosed(ParseExpression);
                AdvanceTrivia(_midExpressionTrivia);
                var stages = Enclosed(ParseFormatStages);
                AdvanceTrivia(_midExpressionTrivia);
                var rightBrace = ExpectNode(TokenKind.RightBrace, "right brace ('}') that closes the interpolation");
                _lexer.Mode = Lexer.LexerMode.String;

                content.Add(new InterpolatedExpressionNode(leftBrace, exp, rightBrace) { Stages = stages });
            }
            
            else throw Error(Current(), $"Unexpected '{Current().value}' inside a string");
        }
        if (AtEnd()) throw Error(openToken, "This string is not closed: expected '\"' before the end of the file");
        var close = ExpectNode(TokenKind.DoubleQuote, "double quotes ('\"')");

        _lexer.Mode = oldMode;
        return new StringExpressionNode(open, [.. content], close);
    }
    
    /// <summary>The `| option, option | option` after the value of an interpolation.</summary>
    private FormatStageNode[] ParseFormatStages()
    {
        List<FormatStageNode> stages = [];
        while (Check(TokenKind.Pipe))
        {
            var pipe = AdvanceNode();
            List<FormatOptionNode> options = [];

            AdvanceTrivia(_midExpressionTrivia);
            while (Check(TokenKind.Identifier))
            {
                var name = AdvanceNode();
                AdvanceTrivia(_midExpressionTrivia);

                TokenNode? equals = null;
                ExpressionNode? value = null;
                if (Check(TokenKind.Equals))
                {
                    equals = AdvanceNode();
                    AdvanceTrivia(_midExpressionTrivia);
                    value = ParseExpression();
                    AdvanceTrivia(_midExpressionTrivia);
                }

                TokenNode? comma = null;
                if (Check(TokenKind.Comma))
                {
                    comma = AdvanceNode();
                    AdvanceTrivia(_midExpressionTrivia);
                }

                options.Add(new FormatOptionNode(name, equals, value, comma));
                if (comma == null) break;
            }

            if (!Check(TokenKind.Pipe) && !Check(TokenKind.RightBrace))
                throw Error(Current(), $"Unexpected '{Current().value}' in the format: expected an option name, '|' or '}}'");

            stages.Add(new FormatStageNode(pipe, [.. options]));
        }
        return [.. stages];
    }

    private CompoundIdentifierExpressionNode ParseCompoundIdentifier()
    {
        List<(TokenNode, TokenNode?)> arguments = [];
        while (!AtEnd())
        {
            var identifier = ExpectNode(TokenKind.Identifier, "identifier");
            AdvanceTrivia(_midExpressionTrivia);
            TokenNode? dot = null;
            if (Check(TokenKind.Dot)) dot = AdvanceNode();
            
            arguments.Add((identifier, dot));
            if (dot == null) break;
        }
        return new CompoundIdentifierExpressionNode([.. arguments]);
    }
    private IdentifierExpressionNode ParseSingleIdentifier()
    {
        var tok = Expect(TokenKind.Identifier, "identifier");
        return new IdentifierExpressionNode(new TokenNode(_trivia.Dump(), tok));
    }

    private List<(ExpressionNode, TokenNode?)> ParseCommaSeparatedExpressionCollection(params TokenKind[] alsoBreaksAt)
    {
        List<(ExpressionNode, TokenNode?)> arguments = [];
        
        while (!AtEnd())
        {
            if (PeekKind() == TokenKind.RightParenthesis || alsoBreaksAt.Contains(PeekKind())) break;
            
            var exp = Enclosed(ParseExpression);
            AdvanceTrivia(_midExpressionTrivia);
            TokenNode? comma = null;
            
            if (!AtEnd() && PeekKind() == TokenKind.Comma)
            {
                comma = AdvanceNode();
                AdvanceTrivia(_midExpressionTrivia);
            }
            
            arguments.Add((exp, comma));
            if (!AtEnd() && alsoBreaksAt.Contains(PeekKind())) break;
        }

        return arguments;
    }
    /// <summary>Words that can follow `]` of an array literal, so `[a] as T` is not the type `[a]as`.</summary>
    private static readonly HashSet<string> _notATypeAfterBracket =
        ["as", "and", "or", "is", "do", "then", "else", "elif", "if", "while", "for", "in", "extends"];

    /// <summary>The arguments between the brackets of an index.</summary>
    private List<(ExpressionNode, TokenNode?)> ParseIndexArguments()
    {
        List<(ExpressionNode, TokenNode?)> arguments = [];

        while (!AtEnd() && !Check(TokenKind.RightBracket))
        {
            var exp = Enclosed(ParseExpression);
            AdvanceTrivia(_midExpressionTrivia);

            TokenNode? comma = null;
            if (!AtEnd() && PeekKind() == TokenKind.Comma)
            {
                comma = AdvanceNode();
                AdvanceTrivia(_midExpressionTrivia);
            }

            arguments.Add((exp, comma));
        }

        return arguments;
    }

    private ArgumentsCollectionNode ParseArgumentCollection()
    {
        var leftParenthesis = ExpectNode(TokenKind.LeftParenthesis, "open parenthesis ('(')");
        AdvanceTrivia(_midExpressionTrivia);
        var args = ParseCommaSeparatedExpressionCollection();
        AdvanceTrivia(_midExpressionTrivia);
        var rightParenthesis = ExpectNode(TokenKind.RightParenthesis, "close parenthesis (')')");
        return new ArgumentsCollectionNode(leftParenthesis, [..args], rightParenthesis);
    }

    private TriviaNode[] ConsumeStatementLeadingTrivia()
    {
        AdvanceTrivia(TokenKind.Whitespace, TokenKind.Comment);
        
        if (Check(TokenKind.Eof)) {}
        else if (Check(TokenKind.RightBrace)) {}
        
        else
        {
            if (Peek() is not { kind: TokenKind.LineFeed or TokenKind.Semicolon })
            {
                var t = Current();
                throw Error(t, $"Expected Line Feed after statement.");
            }
            //while (Peek() is { kind: TokenKind.LineFeed or TokenKind.Semicolon }) AdvanceTrivia();
        }
        
        return _trivia.Dump();
    }
    private TriviaNode[] ConsumeDeclarationsLeadingTrivia()
    {
        AdvanceTrivia(TokenKind.Whitespace, TokenKind.Comment);
        while (Check(TokenKind.Semicolon) || Check(TokenKind.LineFeed)) AdvanceTrivia();
        
        return _trivia.Dump();
    }
    
    private static bool IsAssignOp(TokenKind kind) => kind is TokenKind.Equals
        or TokenKind.AddAssign or TokenKind.SubAssign or TokenKind.MulAssign
        or TokenKind.DivAssign or TokenKind.RestAssign;

    #region Helpers

    private TokenValue? Peek()
    {
        try
        {
            return _peeked ??= _lexer.NextToken();
        }
        catch (EndOfStreamException _)
        {
            _peeked = null;
            return null;
        }
    }
    private TokenKind PeekKind()
    {
        _peeked ??= _lexer.NextToken();
        return _peeked?.kind ?? TokenKind.Eof;
    }

    private bool AtEnd() => Peek() is null;

    private TokenValue Advance()
    {
        var tok = Peek() ?? throw new EndOfStreamException("Reached End Of File");
        _peeked = null;
        return tok;
    }
    private TokenNode AdvanceNode()
    {
        var tok = Peek() ?? throw new EndOfStreamException("Reached End Of File");
        _peeked = null;
        return new TokenNode(_trivia.Dump(), tok);
    }
    private void AdvanceTrivia()
    {
        var tok = Peek() ;
        if (!tok.HasValue) return;
        _peeked = null;
        _trivia.Add(new TriviaNode(tok.Value));
    }
    private void AdvanceTrivia(params TokenKind[] kinds)
    {
        while (!AtEnd())
        {
            var node = PeekKind();
            if (!kinds.Contains(node)) break;
            AdvanceTrivia();
        }
    }
    
    private bool Check(TokenKind kind) => Peek() is { } t && t.kind == kind || Peek() == null && kind == TokenKind.Eof;

    private bool CheckKeyword(string word) => Peek() is { kind: TokenKind.Identifier } t && t.value == word;
    

    private TokenValue Expect(TokenKind kind, string expected)
    {
        if (Check(kind)) return Advance();
        if (Peek() is { } t) throw Error(t, $"Expected {Quote(expected)}, found {Describe(t)}");
        throw Error(EndOfFile(), $"Expected {Quote(expected)}, found the end of the file");
    }
    private TokenNode ExpectNode(string keyword, string expected)
    {
        if (CheckKeyword(keyword)) return new TokenNode(_trivia.Dump(), Advance());
        if (Peek() is { } t) throw Error(t, $"Expected {Quote(expected)}, found {Describe(t)}");
        throw Error(EndOfFile(), $"Expected {Quote(expected)}, found the end of the file");
    }
    private TokenNode ExpectNode(TokenKind kind, string expected)
    {
        if (Check(kind)) return new TokenNode(_trivia.Dump(), Advance());
        if (Peek() is { } t) throw Error(t, $"Expected {Quote(expected)}, found {Describe(t)}");
        throw Error(EndOfFile(), $"Expected {Quote(expected)}, found the end of the file");
    }

    /// <summary>The next token, or the end of the file: where to point an error at.</summary>
    private TokenValue Current() => Peek() ?? EndOfFile();

    private TokenValue EndOfFile()
    {
        var (line, column) = _lexer.Position;
        return new TokenValue("", TokenKind.Eof, line, column);
    }

    /// <summary>What was expected, in quotes unless its description has them already.</summary>
    private static string Quote(string expected) => expected.Contains('\'') ? expected : $"'{expected}'";

    private static string Describe(TokenValue token) => token.kind == TokenKind.LineFeed ? "the end of the line" : $"'{token.value}'";

    private (int, TokenValue?, LexCheckpoint) SaveCheckpoint() => (_trivia.Count, _peeked, _lexer.SaveCheckpoint());
    private void Rollback((int, TokenValue?, LexCheckpoint) cp)
    {
        _trivia.RemoveRange(cp.Item1, _trivia.Count - cp.Item1);
        _peeked = cp.Item2;
        cp.Item3.Restore();
    }
    
    private SyntaxError Error(TokenValue tok, string message) => new (message,
        new SourceLocation(_path, tok.Line, tok.Column, tok.Line, tok.Column + tok.value.Length));
    
    #endregion
    
    [Flags]
    private enum ScopeAllowedDeclarations
    {
        Import = 1 << 0,
        Struct = 1 << 1,
        Typedef = 1 << 2,
        Field = 1 << 3,
        Case = 1 << 4,
        Attributes = 1 << 5,
        Constructor = 1 << 6,
        Destructor = 1 << 7,
    }
}
