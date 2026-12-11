using Tqc.Lsp.Protocol.Types;
using LspRange = Tqc.Lsp.Protocol.Types.Range;

namespace Tqc.CLI.Lsp;

/// <summary>Something declared in the source: what the outline lists, and where the uses of a name lead to.</summary>
internal sealed class DeclaredSymbol(string name, SymbolKind kind, string header, string file, LspRange nameRange, LspRange range)
{
    public string Name => name;
    public SymbolKind Kind => kind;
    /// <summary>The declaration as it is written, up to its body: `func f(int a) int`.</summary>
    public string Header => header;
    public string File => file;
    public LspRange NameRange => nameRange;
    public LspRange Range => range;

    public DeclaredSymbol? Parent { get; set; }
    public List<DeclaredSymbol> Children { get; } = [];
    /// <summary>The parameters of a function, by name.</summary>
    public Dictionary<string, DeclaredSymbol> Parameters { get; } = [];
    /// <summary>The type of a variable or constant, written or taken from its value, as the type checker found it.</summary>
    public string? Type { get; set; }
    public bool IsConst { get; init; }
    /// <summary>Its type is not written: the editor can show it.</summary>
    public bool TypeInferred { get; init; }

    /// <summary>What the editor shows for it: a variable or constant says its type, and the rest, the declaration as it is written.</summary>
    public string Description
    {
        get
        {
            var body = Type is { } type ? $"({(IsConst ? "constant" : "variable")}) {type} {name}" : header;
            // Protection stays inline (`@public func f()`); each of the others goes in a line above.
            var inline = string.Concat(Attributes.Where(a => a.Protection).Select(a => a.Text + " "));
            var above = string.Concat(Attributes.Where(a => !a.Protection).Select(a => a.Text + "\n"));
            return above + inline + body;
        }
    }
    /// <summary>The declaration in a single line, with all of its attributes: what the outline shows next to the name.</summary>
    public string Signature => string.Concat(Attributes.Select(a => a.Text + " ")) + header;
    /// <summary>The attributes written before the declaration, in the order of the source.</summary>
    public List<(string Text, bool Protection)> Attributes { get; } = [];
    /// <summary>The outline lists the declarations of the file and of its types; not the variables and the parameters.</summary>
    public bool InOutline { get; init; } = true;
}

/// <summary>The use of a name: where it is, and what it leads to. `Text` is what to say about it when there is no declaration in the source (a .NET member, a namespace).</summary>
internal sealed record UseSite(LspRange Range, DeclaredSymbol[] Targets, string? Text, string? Constructor = null);

/// <summary>What the editor asks about a file: its outline, the declarations and the uses of names, by position.</summary>
internal sealed class FileIndex(string file)
{
    public string File => file;
    public List<DeclaredSymbol> Outline { get; } = [];
    public List<DeclaredSymbol> Declarations { get; } = [];
    public List<UseSite> Uses { get; } = [];
    /// <summary>Where an argument of a call starts, and the name of the parameter it goes to.</summary>
    public List<(Position Position, string Parameter)> Arguments { get; } = [];

    public DeclaredSymbol? DeclarationAt(Position position) => Declarations.FirstOrDefault(symbol => Contains(symbol.NameRange, position));
    public UseSite? UseAt(Position position) => Uses.FirstOrDefault(use => Contains(use.Range, position));

    /// <summary>The end counts: the cursor right after a name is still on it.</summary>
    public static bool Contains(LspRange range, Position position) =>
        (position.Line, position.Character).CompareTo((range.Start.Line, range.Start.Character)) >= 0
        && (position.Line, position.Character).CompareTo((range.End.Line, range.End.Character)) <= 0;
}
