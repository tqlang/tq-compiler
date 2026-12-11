using Tqc.Core;
using Tqc.IR.ProgramMembers;
using Tqc.IR.ProgramMembers.Tq;
using Tqc.IR.References;
using Tqc.Lsp.Protocol.Types;
using Tqc.Semantics;
using Tqc.Syntax;
using Tqc.Syntax.Nodes;
using LspRange = Tqc.Lsp.Protocol.Types.Range;

namespace Tqc.CLI.Lsp;

/// <summary>
/// Builds what the editor asks about the files: the declarations come from the syntax tree, which has where each one is and
/// how it is written; the uses come from what the compiler resolved, and lead to the declaration of the member when it is in the source.
/// </summary>
internal sealed class SymbolCollector(Func<string, string> readFile)
{
    private readonly Dictionary<string, FileIndex> _files = [];
    private readonly Dictionary<(string File, int Line, int Column), DeclaredSymbol> _byStart = [];
    private readonly Dictionary<string, string[]> _lines = [];

    /// <summary>Where the use that starts at a range is in the list of its file, to replace it without looking at all the others.</summary>
    private readonly Dictionary<(string File, LspRange Range), int> _useIndex = [];

    /// <summary>What a replaced use leaves in its place until the list is closed up.</summary>
    private static readonly UseSite Replaced = new(default!, [], null);

    /// <summary>The index of each file (by full path) of the modules, with the uses that `recorder` has.</summary>
    public Dictionary<string, FileIndex> Collect(IEnumerable<SyntaxNamespaceContainer> roots, ReferenceRecorder recorder)
    {
        foreach (var root in roots)
        foreach (var tree in Trees(root))
        {
            var file = Path.GetFullPath(tree.FilePath);
            var index = _files[file] = new FileIndex(file);
            foreach (var node in tree.Root) Walk(node, index, parent: null, function: null);
        }

        foreach (var (key, type) in recorder.DeclaredTypes)
            if (_byStart.TryGetValue(key, out var declared)) declared.Type = type;

        _signatures = recorder.Signatures;
        foreach (var (location, reference) in recorder.References) AddUse(location, reference);
        foreach (var file in _files.Values) file.Uses.RemoveAll(use => ReferenceEquals(use, Replaced));

        // A `new` says the constructor it chose on the name of the type.
        foreach (var ((path, line, column), constructor) in recorder.Constructors)
        {
            if (!_files.TryGetValue(path, out var file)) continue;
            var at = file.Uses.FindIndex(use => use.Range.Start.Line == line && use.Range.Start.Character >= column
                && (use.Targets.Any(target => target.Kind is SymbolKind.Struct or SymbolKind.Enum) || use.Text?.StartsWith("(struct)") == true));
            if (at >= 0) file.Uses[at] = file.Uses[at] with { Constructor = constructor };
        }

        foreach (var ((path, line, column), parameter) in recorder.ArgumentNames)
        {
            // An argument that is the name of the parameter says it already.
            if (_files.TryGetValue(path, out var file) && !StartsWithName(path, line, column, parameter)) file.Arguments.Add((new Position(line, column), parameter));
        }

        return _files;
    }

    private bool StartsWithName(string file, int line, int column, string name)
    {
        if (!_lines.TryGetValue(file, out var lines))
            _lines[file] = lines = readFile(file).Replace("\r\n", "\n").Split('\n');
        if (line < 0 || line >= lines.Length || column < 0 || column + name.Length > lines[line].Length) return false;

        var text = lines[line];
        return string.CompareOrdinal(text, column, name, 0, name.Length) == 0
            && (column + name.Length == text.Length || !(char.IsLetterOrDigit(text[column + name.Length]) || text[column + name.Length] == '_'));
    }

    private static IEnumerable<SyntaxTree> Trees(SyntaxNamespaceContainer container) =>
        container.Trees.Concat(container.Namespaces.SelectMany(Trees));

    // ---- Declarations

    private static readonly HashSet<string> ProtectionAttributes =
        ["public", "internal", "private", "allowAccessTo", "allowAcessTo", "denyAccessTo", "denyAcessTo"];
    private IReadOnlyDictionary<(string File, int Line, int Column), string> _signatures = new Dictionary<(string, int, int), string>();
    private readonly List<(string Text, bool Protection)> _pendingAttributes = [];

    private void Walk(SyntaxNode node, FileIndex file, DeclaredSymbol? parent, DeclaredSymbol? function)
    {
        switch (node)
        {
            // An attribute is a node of its own before the declaration it is of.
            case AttributeNode attribute:
                _pendingAttributes.Add((Header(file.File, attribute.Span, attribute.Span), ProtectionAttributes.Contains(attribute.Identifier.Value)));
            return;

            case StructDeclarationNode @struct:
            {
                var symbol = Declare(file, @struct, @struct.Name.Token.Span, @struct.Name.Value, SymbolKind.Struct, parent,
                    End(@struct.Implements, @struct.extends?.type, @struct.Parameters, @struct.Name));
                // The parameters of a struct are its types: nothing the editor needs to know where they are.
                foreach (var child in SyntaxChildren.Of(@struct, except: nameof(StructDeclarationNode.Parameters)))
                    Walk(child, file, symbol, function);
            }
            return;

            case TypedefDeclarationNode typedef:
                WalkInside(file, Declare(file, typedef, typedef.Name.Token.Span, typedef.Name.Value, SymbolKind.Enum, parent, End(typedef.Name)), typedef, function);
            return;

            case FunctionDeclarationNode functionNode:
            {
                var symbol = Declare(file, functionNode, functionNode.Name.Token.Span, functionNode.Name.Value,
                    parent is { Kind: SymbolKind.Struct } ? SymbolKind.Method : SymbolKind.Function, parent,
                    End(functionNode.ReturnType, functionNode.Parameters));
                foreach (var child in SyntaxChildren.Of(functionNode)) Walk(child, file, symbol, symbol);
            }
            return;

            case ConstructorDeclarationNode constructor:
            {
                var symbol = Declare(file, constructor, constructor.ConstructorToken.Span, "constructor", SymbolKind.Constructor, parent,
                    End(constructor.ReturnType, constructor.Parameters));
                foreach (var child in SyntaxChildren.Of(constructor)) Walk(child, file, symbol, symbol);
            }
            return;

            case DestructorDeclarationNode destructor:
            {
                var symbol = Declare(file, destructor, destructor.DestructorKeyword.Span, "destructor", SymbolKind.Method, parent,
                    End(destructor.ReturnType, destructor.Parameters));
                foreach (var child in SyntaxChildren.Of(destructor)) Walk(child, file, symbol, symbol);
            }
            return;

            case FieldDeclarationNode field:
                Declare(file, field, field.Name.Token.Span, field.Name.Value, field.IsConst ? SymbolKind.Constant : SymbolKind.Field, parent, End(field.Name),
                    isConst: field.IsConst, inferred: field.Type == null);
            break;

            case PropertyDeclarationNode property:
                Declare(file, property, property.Name.Token.Span, property.Name.Value, SymbolKind.Property, parent, End(property.Name));
            break;

            case ParameterNode parameter when function != null:
            {
                var symbol = Declare(file, parameter, parameter.Name.Token.Span, parameter.Name.Value, SymbolKind.Variable, function,
                    End(parameter.Name), outline: false, prefix: "(parameter) ");
                function.Parameters[symbol.Name] = symbol;
            }
            break;

            case LocalExpressionNode local:
                Declare(file, local, local.Name.Token.Span, local.Name.Value, SymbolKind.Variable, function, End(local.Name), outline: false,
                    isConst: local.IsConst, inferred: local.Type == null);
            break;

            // `value is Foo f` declares `f`.
            case IsExpressionNode { Binding: { } binding }:
                DeclareVariable(file, binding, function);
            break;

            case ForStatementNode @for:
                DeclareVariable(file, @for.Item, function, inferred: true);
                if (@for.Index != null) DeclareVariable(file, @for.Index, function, inferred: true);
            break;
        }

        foreach (var child in SyntaxChildren.Of(node)) Walk(child, file, parent, function);
    }

    private void WalkInside(FileIndex file, DeclaredSymbol symbol, SyntaxNode node, DeclaredSymbol? function)
    {
        foreach (var child in SyntaxChildren.Of(node)) Walk(child, file, symbol, function);
    }

    private void DeclareVariable(FileIndex file, IdentifierExpressionNode name, DeclaredSymbol? function, bool inferred = false)
    {
        var span = name.Token.Span;
        var symbol = new DeclaredSymbol(name.Value, SymbolKind.Variable, $"(variable) {name.Value}", file.File, Range(span), Range(span))
            { InOutline = false, Parent = function, TypeInferred = inferred };
        file.Declarations.Add(symbol);
        _byStart[(file.File, span.LineStart, span.ColStart)] = symbol;
    }

    /// <summary>`end` is the last node of what is the header of the declaration: the rest of it (the body, the value) is left out of it.</summary>
    private DeclaredSymbol Declare(FileIndex file, SyntaxNode node, SourceSpan name, string text, SymbolKind kind, DeclaredSymbol? parent,
        SourceSpan end, bool outline = true, string prefix = "", bool isConst = false, bool inferred = false)
    {
        var span = node.Span;
        var symbol = new DeclaredSymbol(text, kind, prefix + Header(file.File, span, end), file.File, Range(name), Range(span))
        {
            InOutline = outline,
            Parent = parent,
            IsConst = isConst,
            TypeInferred = inferred,
        };

        if (outline)
        {
            symbol.Attributes.AddRange(_pendingAttributes);
            _pendingAttributes.Clear();
        }

        file.Declarations.Add(symbol);
        if (outline) (parent?.Children ?? file.Outline).Add(symbol);
        _byStart[(file.File, span.LineStart, span.ColStart)] = symbol;
        return symbol;
    }

    private static SourceSpan End(params SyntaxNode?[] nodes) =>
        nodes.Where(node => node != null).Select(node => node!.Span).Aggregate(default(SourceSpan?), (a, b) => a == null ? b : a.Value + b) ?? default;

    /// <summary>The text of the declaration, from where it starts to the end of `end`, in one line.</summary>
    private string Header(string file, SourceSpan span, SourceSpan end)
    {
        if (!_lines.TryGetValue(file, out var lines))
            _lines[file] = lines = readFile(file).Replace("\r\n", "\n").Split('\n');

        var (startLine, startColumn, endLine, endColumn) = (span.LineStart, span.ColStart, end.LineEnd, end.ColEnd);
        if (startLine < 0 || endLine >= lines.Length || (endLine, endColumn).CompareTo((startLine, startColumn)) <= 0) return "";

        var parts = new List<string>();
        for (var line = startLine; line <= endLine; line++)
        {
            var text = lines[line];
            var from = line == startLine ? Math.Min(startColumn, text.Length) : 0;
            var to = line == endLine ? Math.Min(endColumn, text.Length) : text.Length;
            if (to > from) parts.Add(text[from..to].Trim());
        }
        return string.Join(" ", parts.Where(part => part.Length > 0));
    }

    private static LspRange Range(SourceSpan span) =>
        new(new Position(Math.Max(0, span.LineStart), Math.Max(0, span.ColStart)), new Position(Math.Max(0, span.LineEnd), Math.Max(0, span.ColEnd)));

    // ---- Uses

    private void AddUse(SourceLocation location, Ref reference)
    {
        var span = location.span;
        if (span.LineStart != span.LineEnd || span.ColEnd <= span.ColStart) return;
        if (string.IsNullOrEmpty(location.filePath) || !_files.TryGetValue(Path.GetFullPath(location.filePath), out var file)) return;

        var range = Range(span);
        var targets = LocationsOf(reference)
            .Where(target => !string.IsNullOrEmpty(target.filePath)) // what the compiler makes up has no source
            .Select(target => _byStart.GetValueOrDefault((Path.GetFullPath(target.filePath), target.span.LineStart, target.span.ColStart)))
            .OfType<DeclaredSymbol>()
            .ToList();

        if (reference is ParameterReference { Parameter.Name: var name }
            && file.Declarations.LastOrDefault(symbol => symbol.Parameters.ContainsKey(name) && Within(symbol.Range, range)) is { } owner)
            targets.Add(owner.Parameters[name]);

        string? text = null;
        if (targets.Count == 0)
        {
            if (SemanticTokenCollector.Classify(reference) is not { } kind) return;
            text = $"({SemanticTokenCollector.TokenTypes[kind]}) {reference}";
            // A .NET method says its parameters and what it returns, when a call chose it.
            if (reference is FunctionTypeReference && _signatures.TryGetValue((file.File, span.LineStart, span.ColStart), out var signature)) text = signature;
        }

        // The binder finds the name of a function by its group; the type checker comes later and records the overload that was chosen
        // for the same name: that is the one to say.
        var key = (file.File, range);
        if (_useIndex.TryGetValue(key, out var previous)) file.Uses[previous] = Replaced;
        _useIndex[key] = file.Uses.Count;
        file.Uses.Add(new UseSite(range, [.. targets], text));
    }

    private static bool Within(LspRange outer, LspRange inner) =>
        FileIndex.Contains(outer, inner.Start) && FileIndex.Contains(outer, inner.End);

    private static IEnumerable<SourceLocation> LocationsOf(Ref reference) => reference switch
    {
        FunctionTypeReference { Function: TqFunction function } => [function.SourceLocation],
        FunctionGroupTypeReference { FunctionGroup: TqFunctionGroup group } => group.Functions.Select(function => function.SourceLocation),
        StructTypeReference { Struct: TqStruct @struct } => [@struct.SourceLocation],
        StructTypeReference { Struct: GenericInstance { Definition: TqStruct definition } } => [definition.SourceLocation],
        TypeMetaReference { Type: TqStruct @struct } => [@struct.SourceLocation],
        TypeMetaReference { Type: GenericInstance { Definition: TqStruct definition } } => [definition.SourceLocation],
        TypeMetaReference { Type: TqTypedef typedef } => [typedef.SourceLocation],
        TypedefTypeReference { Typedef: var typedef } => [typedef.SourceLocation],
        FieldReference { Field: TqField field } => [field.SourceLocation],
        PropertyReference { Property: var property } => [property.SourceLocation],
        LocalReference { Local: var local } => [local.Location],
        _ => [],
    };
}
