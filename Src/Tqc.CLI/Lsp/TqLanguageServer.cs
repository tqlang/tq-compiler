using Tqc.Diagnostics;
using Tqc.Dotnet.ProgramMembers;
using Tqc.IR.ProgramMembers;
using Tqc.IR.ProgramMembers.Tq;
using Tqc.Semantics;
using Tqc.Lsp.Protocol;
using Tqc.Lsp.Protocol.Types;
using LspDiagnostic = Tqc.Lsp.Protocol.Types.Diagnostic;
using LspRange = Tqc.Lsp.Protocol.Types.Range;

namespace Tqc.CLI.Lsp;

/// <summary>What the editor shows about a document: `Level` is `ok`, `warning` or `error`; `Message` says what is wrong.</summary>
internal sealed record ProjectStatus(string Uri, string Level, string? Message);

/// <summary>
/// The language server of Tq, `tqc lsp`. It talks to the editor through the standard input and output, and analyses the project
/// of the files the editor has open (the nearest `build.toml` above each one, or the file of `--build-file`) each time they change.
/// </summary>
internal sealed class TqLanguageServer : LanguageServer
{
    /// <summary>The time with no changes before a project is analysed, so that typing does not start one for each key.</summary>
    private static readonly TimeSpan Delay = TimeSpan.FromMilliseconds(300);

    private const string DefaultBuildFile = "build.toml";
    private const string Source = "tq";

    private readonly ProjectAnalyser _analyser = new();
    private readonly string? _buildFile;

    // The files the editor has open, with what it has in them. Read from the thread of the analysis too.
    private readonly Dictionary<string, string> _documents = [];
    private readonly object _documentsLock = new();

    // The files with diagnostics published by the last analysis of each project, so the ones that got fixed are cleared.
    private readonly Dictionary<string, HashSet<string>> _published = [];

    private readonly SemaphoreSlim _analysing = new(1, 1);
    private readonly Dictionary<string, CancellationTokenSource> _scheduled = [];

    // Completed when the analysis that is waiting (or running) for a project is done: what asks for the tokens of a file
    // waits for it, so it does not get the positions of a text that is not the one in the editor anymore.
    private readonly Dictionary<string, TaskCompletionSource> _settled = [];

    // The encoded tokens of each file, from the last analysis that got to the end.
    private readonly Dictionary<string, int[]> _tokens = [];
    private readonly Dictionary<string, HashSet<string>> _tokenFiles = [];

    // What the editor asks about the names of each file. The last analysis with no syntax errors: the outline stays
    // while a line is half written, a little out of place, rather than going away.
    private readonly Dictionary<string, FileIndex> _index = [];

    // The problems the user was already told about, so the same one does not come up on each change.
    private readonly HashSet<string> _warned = [];
    private static readonly TimeSpan TokensTimeout = TimeSpan.FromSeconds(10);

    private TqLanguageServer(Stream input, Stream output, string? buildFile) : base(input, output) => _buildFile = buildFile;

    public static int Run(string[] args)
    {
        string? buildFile = null;
        foreach (var argument in args)
            if (argument.StartsWith("--build-file=")) buildFile = Path.GetFullPath(argument["--build-file=".Length..]);

        // The standard output belongs to the protocol: anything the compiler writes there would break the messages.
        var output = Console.OpenStandardOutput();
        Console.SetOut(Console.Error);

        return new TqLanguageServer(Console.OpenStandardInput(), output, buildFile).RunAsync().GetAwaiter().GetResult();
    }

    protected override Task<InitializeResult> InitializeAsync(InitializeParams parameters) =>
        Task.FromResult(new InitializeResult(new ServerCapabilities
        {
            TextDocumentSync = new TextDocumentSyncOptions(),
            SemanticTokensProvider = new SemanticTokensOptions(
                new SemanticTokensLegend(SemanticTokenCollector.TokenTypes, SemanticTokenCollector.TokenModifiers)),
            HoverProvider = true,
            DefinitionProvider = true,
            DocumentSymbolProvider = true,
            FoldingRangeProvider = true,
            InlayHintProvider = true,
            CompletionProvider = new CompletionOptions { TriggerCharacters = ["."] },
        })
        {
            ServerInfo = new ServerInfo("tqc lsp"),
        });

    protected override Task DidOpenAsync(TextDocumentItem document)
    {
        var path = DocumentUri.ToPath(document.Uri);
        lock (_documentsLock) _documents[path] = document.Text;
        Schedule(path);
        return Task.CompletedTask;
    }

    protected override Task DidChangeAsync(VersionedTextDocumentIdentifier document, TextDocumentContentChangeEvent[] changes)
    {
        var path = DocumentUri.ToPath(document.Uri);
        // The server asks for the whole text on each change, so the last change is the document.
        if (changes.LastOrDefault(change => change.Range == null) is { } whole)
            lock (_documentsLock) _documents[path] = whole.Text;
        Schedule(path);
        return Task.CompletedTask;
    }

    protected override Task DidSaveAsync(TextDocumentIdentifier document)
    {
        Schedule(DocumentUri.ToPath(document.Uri));
        return Task.CompletedTask;
    }

    protected override Task DidCloseAsync(TextDocumentIdentifier document)
    {
        var path = DocumentUri.ToPath(document.Uri);
        lock (_documentsLock) _documents.Remove(path);
        // What is on disk may be different from what the editor had.
        Schedule(path);
        return Task.CompletedTask;
    }

    /// <summary>Waits for the analysis of what the editor sent last, so that the answer is about the text that is there.</summary>
    private async Task<string> SettledPathAsync(TextDocumentIdentifier document)
    {
        var path = Path.GetFullPath(DocumentUri.ToPath(document.Uri));

        if (FindBuildFile(path) is { } buildFile)
        {
            Task? settled;
            lock (_scheduled) settled = _settled.GetValueOrDefault(buildFile)?.Task;
            if (settled is { IsCompleted: false }) await Task.WhenAny(settled, Task.Delay(TokensTimeout));
        }

        return path;
    }

    private FileIndex? IndexOf(string path)
    {
        lock (_tokens) return _index.GetValueOrDefault(path);
    }

    protected override async Task<SemanticTokens?> SemanticTokensFullAsync(TextDocumentIdentifier document)
    {
        var path = await SettledPathAsync(document);
        lock (_tokens) return new SemanticTokens(_tokens.GetValueOrDefault(path) ?? []);
    }

    protected override async Task<Hover?> HoverAsync(TextDocumentIdentifier document, Position position)
    {
        if (IndexOf(await SettledPathAsync(document)) is not { } file) return null;

        if (file.UseAt(position) is { } use)
        {
            var text = use.Targets.Length > 0 ? DescribeTargets(use.Targets) : $"```tq\n{use.Text}\n```";
            if (use.Constructor != null) text += $"\n\n```tq\n{use.Constructor}\n```";
            return new Hover(Markdown(text)) { Range = use.Range };
        }

        if (file.DeclarationAt(position) is { } declaration)
            return new Hover(Markdown(DescribeTargets([declaration]))) { Range = declaration.NameRange };

        return null;
    }

    /// <summary>The types of the variables whose type is not written, and the names of the parameters before the arguments of calls.</summary>
    protected override async Task<InlayHint[]?> InlayHintsAsync(TextDocumentIdentifier document, LspRange range)
    {
        if (IndexOf(await SettledPathAsync(document)) is not { } file) return null;

        bool Inside(Position position) =>
            (position.Line, position.Character).CompareTo((range.Start.Line, range.Start.Character)) >= 0
            && (position.Line, position.Character).CompareTo((range.End.Line, range.End.Character)) <= 0;

        var types = file.Declarations
            .Where(symbol => symbol is { TypeInferred: true, Type: not null } && Inside(symbol.NameRange.Start))
            .Select(symbol => new InlayHint(symbol.NameRange.Start, symbol.Type!) { Kind = InlayHintKind.Type, PaddingRight = true });

        var parameters = file.Arguments
            .Where(argument => Inside(argument.Position))
            .Select(argument => new InlayHint(argument.Position, $"{argument.Parameter}:") { Kind = InlayHintKind.Parameter, PaddingRight = true });

        return [..types, ..parameters];
    }

    protected override async Task<Location[]?> DefinitionAsync(TextDocumentIdentifier document, Position position)
    {
        if (IndexOf(await SettledPathAsync(document)) is not { } file) return null;
        if (file.UseAt(position) is { Targets.Length: > 0 } use)
            return [.. use.Targets.Select(target => new Location(DocumentUri.FromPath(target.File), target.NameRange))];

        // On the name where something is declared the answer is that same place, as editors expect.
        if (file.DeclarationAt(position) is { } declaration)
            return [new Location(DocumentUri.FromPath(declaration.File), declaration.NameRange)];

        return null;
    }

    protected override async Task<CompletionItem[]?> CompletionAsync(TextDocumentIdentifier document, Position position)
    {
        var path = await SettledPathAsync(document);
        if (FindBuildFile(path) is not { } buildFile || !File.Exists(buildFile)) return null;

        // The project is read again with the cursor: the member being typed would be a syntax error, or take the next line, otherwise.
        CompletionRecorder completion;
        await _analysing.WaitAsync();
        try { completion = _analyser.Complete(buildFile, ReadFile, path, position.Line, position.Character); }
        catch (Exception exception)
        {
            await LogAsync(MessageType.Error, $"Could not complete in '{buildFile}': {exception}");
            return null;
        }
        finally { _analysing.Release(); }

        return completion.Members == null ? null
            : [.. completion.Members.Select(member => ToCompletionItem(member, completion.OfNamespace)).OrderBy(item => item.Label, StringComparer.Ordinal)];
    }

    private static CompletionItem ToCompletionItem(IMember member, bool inNamespace)
    {
        var (kind, detail) = member switch
        {
            INamespace => (CompletionItemKind.Module, "namespace"),
            DotnetEnum => (CompletionItemKind.Enum, "enum"),
            DotnetInterface => (CompletionItemKind.Interface, "interface"),
            IProtocol => (CompletionItemKind.Interface, "protocol"),
            IStruct => (CompletionItemKind.Struct, "struct"),
            TqTypedef => (CompletionItemKind.Enum, "typedef"),
            IType => (CompletionItemKind.Class, "type"),
            IMethod { IsConstructor: true } => (CompletionItemKind.Constructor, "constructor"),
            IFunctionGroup or IFunction => (inNamespace ? CompletionItemKind.Function : CompletionItemKind.Method, inNamespace ? "function" : "method"),
            TqProperty or DotnetProperty => (CompletionItemKind.Property, "property"),
            DotnetEvent => (CompletionItemKind.Event, "event"),
            IField => (CompletionItemKind.Field, "field"),
            _ => (CompletionItemKind.Text, ""),
        };
        return new CompletionItem(member.Name, kind) { Detail = detail == "" ? null : detail };
    }

    /// <summary>From the text alone, not from the analysis: the ranges are there while the code is half written, which is when they are folded.</summary>
    protected override Task<FoldingRange[]?> FoldingRangesAsync(TextDocumentIdentifier document)
    {
        var path = Path.GetFullPath(DocumentUri.ToPath(document.Uri));
        string? text;
        lock (_documentsLock) text = _documents.GetValueOrDefault(path) ?? _documents.GetValueOrDefault(DocumentUri.ToPath(document.Uri));
        return Task.FromResult(text == null ? null : FoldingRangeCollector.Collect(text));
    }

    protected override async Task<DocumentSymbol[]?> DocumentSymbolsAsync(TextDocumentIdentifier document)
    {
        var file = IndexOf(await SettledPathAsync(document));
        return file == null ? null : [.. file.Outline.Select(ToDocumentSymbol)];
    }

    private static DocumentSymbol ToDocumentSymbol(DeclaredSymbol symbol) =>
        new(symbol.Name, symbol.Kind, symbol.Range, symbol.NameRange)
        {
            Detail = symbol.Signature,
            Children = symbol.Children.Count == 0 ? null : [.. symbol.Children.Select(ToDocumentSymbol)],
        };

    private static MarkupContent Markdown(string value) => new(MarkupContent.Markdown, value);

    /// <summary>The declarations as they are written; the ones of a type say which one it is.</summary>
    private static string DescribeTargets(DeclaredSymbol[] targets)
    {
        var text = string.Join("\n\n", targets.Select(target =>
            $"```tq\n{target.Description}\n```"));
        if (targets is [{ Parent: { } parent }] && parent.Kind is SymbolKind.Struct or SymbolKind.Enum)
            text += $"\n\nIn `{parent.Name}`";
        return text;
    }

    /// <summary>Tells the editor how the project of a document is: the status of the document, and a message the first time there is something wrong.</summary>
    private async Task ReportAsync(string documentPath, string level, string? message)
    {
        await NotifyAsync("tq/status", new ProjectStatus(DocumentUri.FromPath(documentPath), level, message));

        if (message == null) return;
        bool first;
        lock (_warned) first = _warned.Add($"{documentPath}|{message}");
        if (first) await ShowMessageAsync(level == "error" ? MessageType.Error : MessageType.Warning, message);
    }

    private string? FindBuildFile(string documentPath)
    {
        if (_buildFile != null) return _buildFile;

        for (var directory = Path.GetDirectoryName(documentPath); directory != null; directory = Path.GetDirectoryName(directory))
        {
            var candidate = Path.Combine(directory, DefaultBuildFile);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private void Schedule(string documentPath)
    {
        var buildFile = FindBuildFile(documentPath);
        if (buildFile == null)
        {
            _ = ReportAsync(documentPath, "warning",
                $"No '{DefaultBuildFile}' was found above '{Path.GetFileName(documentPath)}', so it is not analysed. " +
                "Put one in a folder above it, or set 'tq.server.buildFile'.");
            return;
        }
        if (!File.Exists(buildFile))
        {
            _ = ReportAsync(documentPath, "warning", $"The build file '{buildFile}' does not exist. Check the setting 'tq.server.buildFile'.");
            return;
        }

        CancellationTokenSource source;
        lock (_scheduled)
        {
            if (_scheduled.Remove(buildFile, out var previous)) previous.Cancel();
            source = _scheduled[buildFile] = new CancellationTokenSource();
            if (!_settled.TryGetValue(buildFile, out var settled) || settled.Task.IsCompleted)
                _settled[buildFile] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        _ = Task.Delay(Delay, source.Token).ContinueWith(async delay =>
        {
            if (delay.IsCanceled) return;
            await AnalyseAsync(buildFile, source);
        }, TaskScheduler.Default).Unwrap();
    }

    private async Task AnalyseAsync(string buildFile, CancellationTokenSource source)
    {
        await _analysing.WaitAsync();
        try
        {
            AnalysisResult result;
            try { result = _analyser.Analyse(buildFile, ReadFile); }
            catch (Exception exception)
            {
                await LogAsync(MessageType.Error, $"Could not analyse '{buildFile}': {exception}");

                // The build file is wrong (not valid, a module that does not exist), or the compiler failed: either way the user needs to know.
                var message = $"Could not analyse the project '{Path.GetFileName(buildFile)}': {exception.Message.Split('\n')[0]}";
                foreach (var document in OpenDocumentsOf(buildFile)) await ReportAsync(document, "error", message);
                return;
            }

            foreach (var document in OpenDocumentsOf(buildFile))
                if (result.Files.Contains(document)) await ReportAsync(document, "ok", null);
                else await ReportAsync(document, "warning",
                    $"'{Path.GetFileName(document)}' is not in any module of '{Path.GetFileName(buildFile)}', so it is not analysed. Check the 'path' of its module.");

            lock (_tokens)
            {
                // The files that were analysed and now have no tokens (a syntax error) lose the ones they had: they are not where they were.
                foreach (var file in _tokenFiles.GetValueOrDefault(buildFile) ?? []) _tokens.Remove(file);
                foreach (var (file, tokens) in result.Tokens) _tokens[file] = SemanticTokensEncoder.Encode(tokens);
                _tokenFiles[buildFile] = [.. result.Tokens.Keys];
                foreach (var (file, index) in result.Index) _index[file] = index;
            }

            await PublishAsync(buildFile, result.Diagnostics);
        }
        finally
        {
            _analysing.Release();

            // Done, unless a later change has already asked for another analysis.
            lock (_scheduled)
                if (_scheduled.TryGetValue(buildFile, out var current) && ReferenceEquals(current, source))
                {
                    _scheduled.Remove(buildFile);
                    if (_settled.TryGetValue(buildFile, out var settled)) settled.TrySetResult();
                }
        }
    }

    private string[] OpenDocumentsOf(string buildFile)
    {
        string[] documents;
        lock (_documentsLock) documents = [.. _documents.Keys];
        return [.. documents.Where(document => FindBuildFile(document) == buildFile).Select(Path.GetFullPath)];
    }

    private string ReadFile(string path)
    {
        lock (_documentsLock)
            if (_documents.TryGetValue(path, out var text)) return text;
        return File.ReadAllText(path);
    }

    private async Task PublishAsync(string buildFile, DiagnosticBag bag)
    {
        var byFile = new Dictionary<string, List<LspDiagnostic>>();

        foreach (var diagnostic in bag)
        {
            if (diagnostic is CompilationError { Location: { } location } error)
            {
                var file = Path.GetFullPath(location.filePath);
                if (!byFile.TryGetValue(file, out var list)) byFile[file] = list = [];
                list.Add(Convert(error, location));
            }
            else await LogAsync(MessageType.Error, diagnostic.Message);
        }

        var before = _published.GetValueOrDefault(buildFile) ?? [];
        _published[buildFile] = [.. byFile.Keys];

        foreach (var file in byFile.Keys.Union(before))
        {
            var diagnostics = byFile.TryGetValue(file, out var list) ? list.ToArray() : [];
            await PublishDiagnosticsAsync(DocumentUri.FromPath(file), diagnostics);
        }
    }

    private static LspDiagnostic Convert(CompilationError error, Tqc.Core.SourceLocation location)
    {
        var span = location.span;
        var start = new Position(Math.Max(0, span.LineStart), Math.Max(0, span.ColStart));
        var end = new Position(Math.Max(start.Line, span.LineEnd), Math.Max(0, span.ColEnd));
        // A span that is empty or goes back would not be shown: mark at least one character.
        if (end.Line == start.Line && end.Character <= start.Character) end = new Position(start.Line, start.Character + 1);

        return new LspDiagnostic(new LspRange(start, end), error.Message)
        {
            Severity = DiagnosticSeverity.Error,
            Source = Source,
        };
    }
}
