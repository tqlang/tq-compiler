using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tqc.Lsp.Protocol.Types;

// The messages and structures of the Language Server Protocol 3.17 that the server uses. Positions are lines and characters
// (UTF-16 code units) counted from zero.

public record Position(int Line, int Character);
public record Range(Position Start, Position End);

public enum DiagnosticSeverity { Error = 1, Warning = 2, Information = 3, Hint = 4 }

public record Diagnostic(Range Range, string Message)
{
    public DiagnosticSeverity? Severity { get; init; }
    public string? Source { get; init; }
    public string? Code { get; init; }
}

public record PublishDiagnosticsParams(string Uri, Diagnostic[] Diagnostics)
{
    public int? Version { get; init; }
}

public record TextDocumentIdentifier(string Uri);
public record VersionedTextDocumentIdentifier(string Uri, int Version);
public record TextDocumentItem(string Uri, string LanguageId, int Version, string Text);

public record DidOpenTextDocumentParams(TextDocumentItem TextDocument);
public record DidChangeTextDocumentParams(VersionedTextDocumentIdentifier TextDocument, TextDocumentContentChangeEvent[] ContentChanges);
public record DidCloseTextDocumentParams(TextDocumentIdentifier TextDocument);
public record DidSaveTextDocumentParams(TextDocumentIdentifier TextDocument)
{
    public string? Text { get; init; }
}

/// <summary>A change of the document: with no range, `Text` is the whole new content.</summary>
public record TextDocumentContentChangeEvent(string Text)
{
    public Range? Range { get; init; }
}

public record WorkspaceFolder(string Uri, string Name);

public record InitializeParams
{
    public string? RootUri { get; init; }
    public WorkspaceFolder[]? WorkspaceFolders { get; init; }
    public JsonElement? InitializationOptions { get; init; }
}

public enum TextDocumentSyncKind { None = 0, Full = 1, Incremental = 2 }

public record SaveOptions { public bool IncludeText { get; init; } }

public record TextDocumentSyncOptions
{
    public bool OpenClose { get; init; } = true;
    public TextDocumentSyncKind Change { get; init; } = TextDocumentSyncKind.Full;
    public SaveOptions? Save { get; init; } = new();
}

public record SemanticTokensLegend(string[] TokenTypes, string[] TokenModifiers);

public record SemanticTokensOptions(SemanticTokensLegend Legend)
{
    public bool Full { get; init; } = true;
}

public record SemanticTokensParams(TextDocumentIdentifier TextDocument);

/// <summary>The tokens of a document encoded as the protocol asks: see <see cref="SemanticTokensEncoder"/>.</summary>
public record SemanticTokens(int[] Data);

public record TextDocumentPositionParams(TextDocumentIdentifier TextDocument, Position Position);
public record DocumentSymbolParams(TextDocumentIdentifier TextDocument);

public record FoldingRangeParams(TextDocumentIdentifier TextDocument);

/// <summary>The kinds of folding range the editor knows: they decide what "fold all comments" and the like fold.</summary>
public static class FoldingRangeKind
{
    public const string Comment = "comment", Imports = "imports", Region = "region";
}

/// <summary>Lines the editor can fold: the first stays, the others (up to the end line, the end line too) are hidden.</summary>
public record FoldingRange(int StartLine, int EndLine)
{
    public string? Kind { get; init; }
}

public record Location(string Uri, Range Range);

public record MarkupContent(string Kind, string Value)
{
    public const string Markdown = "markdown";
    public const string PlainText = "plaintext";
}

public record Hover(MarkupContent Contents)
{
    public Range? Range { get; init; }
}

public enum SymbolKind
{
    File = 1, Module = 2, Namespace = 3, Package = 4, Class = 5, Method = 6, Property = 7, Field = 8, Constructor = 9, Enum = 10,
    Interface = 11, Function = 12, Variable = 13, Constant = 14, String = 15, Number = 16, Boolean = 17, Array = 18, Object = 19,
    Key = 20, Null = 21, EnumMember = 22, Struct = 23, Event = 24, Operator = 25, TypeParameter = 26,
}

/// <summary>A symbol of a document with the ones inside it. `Range` is all of it, `SelectionRange` is its name (inside `Range`).</summary>
public record DocumentSymbol(string Name, SymbolKind Kind, Range Range, Range SelectionRange)
{
    public string? Detail { get; init; }
    public DocumentSymbol[]? Children { get; init; }
}

public enum CompletionItemKind
{
    Text = 1, Method = 2, Function = 3, Constructor = 4, Field = 5, Variable = 6, Class = 7, Interface = 8, Module = 9, Property = 10,
    Unit = 11, Value = 12, Enum = 13, Keyword = 14, Snippet = 15, Color = 16, File = 17, Reference = 18, Folder = 19, EnumMember = 20,
    Constant = 21, Struct = 22, Event = 23, Operator = 24, TypeParameter = 25,
}

/// <summary>One suggestion. What the editor inserts is the label, unless `InsertText` says otherwise.</summary>
public record CompletionItem(string Label, CompletionItemKind Kind)
{
    public string? Detail { get; init; }
}

public record CompletionOptions
{
    /// <summary>The characters that ask for suggestions as soon as they are typed.</summary>
    public string[]? TriggerCharacters { get; init; }
}

public record InlayHintParams(TextDocumentIdentifier TextDocument, Range Range);

public enum InlayHintKind { Type = 1, Parameter = 2 }

/// <summary>A text the editor shows inside the code, without it being in the file: `: i32` after a name, `name:` before an argument.</summary>
public record InlayHint(Position Position, string Label)
{
    public InlayHintKind? Kind { get; init; }
    public bool PaddingLeft { get; init; }
    public bool PaddingRight { get; init; }
}

public record ServerCapabilities
{
    public bool InlayHintProvider { get; init; }
    public CompletionOptions? CompletionProvider { get; init; }
    public bool HoverProvider { get; init; }
    public bool DefinitionProvider { get; init; }
    public bool DocumentSymbolProvider { get; init; }
    public bool FoldingRangeProvider { get; init; }
    public TextDocumentSyncOptions? TextDocumentSync { get; init; }
    public SemanticTokensOptions? SemanticTokensProvider { get; init; }
}

public record ServerInfo(string Name, string? Version = null);

public record InitializeResult(ServerCapabilities Capabilities)
{
    public ServerInfo? ServerInfo { get; init; }
}

public enum MessageType { Error = 1, Warning = 2, Info = 3, Log = 4 }

public record LogMessageParams(MessageType Type, string Message);
public record ShowMessageParams(MessageType Type, string Message);
