using Tqc.Lsp.Protocol.JsonRpc;
using Tqc.Lsp.Protocol.Types;

namespace Tqc.Lsp.Protocol;

/// <summary>
/// The lifecycle and the text synchronization of a language server: `initialize`, `shutdown` and `exit`, and the notifications of
/// the documents the editor has open. A server derives from this class and overrides what it handles.
/// </summary>
public abstract class LanguageServer
{
    private readonly JsonRpcConnection _connection;
    private bool _shutdown;

    protected LanguageServer(Stream input, Stream output)
    {
        _connection = new JsonRpcConnection(new MessageTransport(input, output));

        _connection.OnRequest<InitializeParams, InitializeResult>("initialize", InitializeAsync);
        _connection.OnNotification("initialized", InitializedAsync);
        _connection.OnRequest<object?, object?>("shutdown", _ => { _shutdown = true; return Task.FromResult<object?>(null); });
        _connection.OnNotification("exit", () => { _connection.Stop(); return Task.CompletedTask; });

        _connection.OnRequest<SemanticTokensParams, SemanticTokens?>("textDocument/semanticTokens/full", p => SemanticTokensFullAsync(p.TextDocument));

        _connection.OnRequest<TextDocumentPositionParams, Hover?>("textDocument/hover", p => HoverAsync(p.TextDocument, p.Position));
        _connection.OnRequest<TextDocumentPositionParams, Location[]?>("textDocument/definition", p => DefinitionAsync(p.TextDocument, p.Position));
        _connection.OnRequest<TextDocumentPositionParams, CompletionItem[]?>("textDocument/completion", p => CompletionAsync(p.TextDocument, p.Position));
        _connection.OnRequest<DocumentSymbolParams, DocumentSymbol[]?>("textDocument/documentSymbol", p => DocumentSymbolsAsync(p.TextDocument));
        _connection.OnRequest<FoldingRangeParams, FoldingRange[]?>("textDocument/foldingRange", p => FoldingRangesAsync(p.TextDocument));
        _connection.OnRequest<InlayHintParams, InlayHint[]?>("textDocument/inlayHint", p => InlayHintsAsync(p.TextDocument, p.Range));

        _connection.OnNotification<DidOpenTextDocumentParams>("textDocument/didOpen", p => DidOpenAsync(p.TextDocument));
        _connection.OnNotification<DidChangeTextDocumentParams>("textDocument/didChange", p => DidChangeAsync(p.TextDocument, p.ContentChanges));
        _connection.OnNotification<DidCloseTextDocumentParams>("textDocument/didClose", p => DidCloseAsync(p.TextDocument));
        _connection.OnNotification<DidSaveTextDocumentParams>("textDocument/didSave", p => DidSaveAsync(p.TextDocument));
    }

    /// <summary>Handles messages until the editor ends the session. The result is the exit code: 0 when `shutdown` came before `exit`.</summary>
    public async Task<int> RunAsync()
    {
        await _connection.ListenAsync();
        return _shutdown ? 0 : 1;
    }

    protected abstract Task<InitializeResult> InitializeAsync(InitializeParams parameters);
    protected virtual Task InitializedAsync() => Task.CompletedTask;

    /// <summary>The tokens of the document, when the server declares a `SemanticTokensProvider`.</summary>
    protected virtual Task<SemanticTokens?> SemanticTokensFullAsync(TextDocumentIdentifier document) => Task.FromResult<SemanticTokens?>(null);

    protected virtual Task<Hover?> HoverAsync(TextDocumentIdentifier document, Position position) => Task.FromResult<Hover?>(null);
    protected virtual Task<Location[]?> DefinitionAsync(TextDocumentIdentifier document, Position position) => Task.FromResult<Location[]?>(null);
    /// <summary>What can be written at the position, when the server declares a `CompletionProvider`.</summary>
    protected virtual Task<CompletionItem[]?> CompletionAsync(TextDocumentIdentifier document, Position position) => Task.FromResult<CompletionItem[]?>(null);
    protected virtual Task<DocumentSymbol[]?> DocumentSymbolsAsync(TextDocumentIdentifier document) => Task.FromResult<DocumentSymbol[]?>(null);

    /// <summary>The lines the editor can fold, when the server declares a `FoldingRangeProvider`.</summary>
    protected virtual Task<FoldingRange[]?> FoldingRangesAsync(TextDocumentIdentifier document) => Task.FromResult<FoldingRange[]?>(null);

    /// <summary>The hints inside the range, when the server declares an `InlayHintProvider`.</summary>
    protected virtual Task<InlayHint[]?> InlayHintsAsync(TextDocumentIdentifier document, Types.Range range) => Task.FromResult<InlayHint[]?>(null);

    protected virtual Task DidOpenAsync(TextDocumentItem document) => Task.CompletedTask;
    protected virtual Task DidChangeAsync(VersionedTextDocumentIdentifier document, TextDocumentContentChangeEvent[] changes) => Task.CompletedTask;
    protected virtual Task DidCloseAsync(TextDocumentIdentifier document) => Task.CompletedTask;
    protected virtual Task DidSaveAsync(TextDocumentIdentifier document) => Task.CompletedTask;

    protected Task PublishDiagnosticsAsync(string uri, Types.Diagnostic[] diagnostics) =>
        _connection.NotifyAsync("textDocument/publishDiagnostics", new PublishDiagnosticsParams(uri, diagnostics));

    /// <summary>Sends a notification of the server's own, which the editor handles if its client knows `method`.</summary>
    protected Task NotifyAsync<TParams>(string method, TParams parameters) => _connection.NotifyAsync(method, parameters);

    /// <summary>A message the editor shows to the user.</summary>
    protected Task ShowMessageAsync(MessageType type, string message) =>
        _connection.NotifyAsync("window/showMessage", new ShowMessageParams(type, message));

    protected Task LogAsync(MessageType type, string message) =>
        _connection.NotifyAsync("window/logMessage", new LogMessageParams(type, message));
}
