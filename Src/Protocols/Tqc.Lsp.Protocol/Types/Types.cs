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

public record ServerCapabilities
{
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
