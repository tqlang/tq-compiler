using Mono.Cecil;
using Mono.Cecil.Cil;
using Tqc.Core;

namespace Tqc.Backend.Cecil;

/// <summary>
/// The debug information of a function (what goes to the `.pdb`): where each statement is in the source, the variables that it declares and
/// the blocks where they are valid.
/// </summary>
internal sealed partial class BodyEmitter
{
    /// <summary>The marks of statements, by the index of the instruction where they start (the instructions are kept by object, the index only orders them).</summary>
    private readonly List<(int Index, Instruction Anchor, SequencePoint Point)> _marks = [];

    /// <summary>A block while its code is made: where it starts, its variables and the blocks inside it that have variables.</summary>
    private sealed class PendingScope(int start)
    {
        public int Start { get; } = start;
        public List<(VariableDefinition Variable, string Name)> Variables { get; } = [];
        public List<ScopeDebugInformation> Children { get; } = [];
    }

    private readonly PendingScope _rootScope = new(0);
    private readonly Stack<PendingScope> _scopes = new();
    private readonly List<(ScopeDebugInformation Scope, Instruction Last)> _openScopes = [];

    private PendingScope CurrentScope => _scopes.Count > 0 ? _scopes.Peek() : _rootScope;

    /// <summary>Starts a block: the variables that are declared from here belong to it.</summary>
    private PendingScope BeginScope()
    {
        var scope = new PendingScope(_il.Body.Instructions.Count);
        _scopes.Push(scope);
        return scope;
    }

    /// <summary>
    /// Ends the block. A block with no variable of its own and no block with variables inside is nothing to the debugger; any other
    /// is from the first instruction of its code to the one after the last (known when the code of the function is complete).
    /// </summary>
    private void EndScope(PendingScope scope)
    {
        _scopes.Pop();

        var code = _il.Body.Instructions;
        if (scope.Variables.Count == 0 && scope.Children.Count == 0 || scope.Start >= code.Count) return;

        var real = BuildScope(scope, code[scope.Start]);
        _openScopes.Add((real, code[^1]));
        CurrentScope.Children.Add(real);
    }

    private static ScopeDebugInformation BuildScope(PendingScope scope, Instruction start)
    {
        var real = new ScopeDebugInformation(start, null);
        foreach (var (variable, name) in scope.Variables) real.Variables.Add(new VariableDebugInformation(variable, name));
        foreach (var child in scope.Children) real.Scopes.Add(child);
        return real;
    }

    /// <summary>The name of a variable of the program, for the debugger (what the compiler makes for itself has none).</summary>
    private void NameVariable(VariableDefinition variable, string? name)
    {
        if (string.IsNullOrEmpty(name) || !(char.IsLetter(name[0]) || name[0] == '_')) return;
        CurrentScope.Variables.Add((variable, name));
    }

    /// <summary>The statement whose code starts at the instruction: the debugger stops here, and the range goes up to the next one.</summary>
    private void MarkStatement(int index, SourceLocation location, SourceLocation? stopsAt = null)
    {
        var code = _il.Body.Instructions;
        if (index < 0 || index >= code.Count || _owner.DocumentFor(location.filePath) is not { } document) return;

        var span = location.span;
        var (startLine, startColumn) = (span.LineStart + 1, span.ColStart + 1);
        var (endLine, endColumn) = (span.LineEnd + 1, span.ColEnd + 1);
        if (startLine < 1) return;

        // A statement with a block inside it (a `catch`) is only what comes before the block: the statements of the block are marked by themselves, and
        // a range that has them inside would be the one the debugger finds for their lines.
        if (stopsAt is { } block && block.span.LineStart + 1 >= startLine) (endLine, endColumn) = (block.span.LineStart + 1, block.span.ColStart + 2);

        if (endLine < startLine || endLine == startLine && endColumn <= startColumn) (endLine, endColumn) = (startLine, startColumn + 1);

        AddMark(index, new SequencePoint(code[index], document)
        {
            StartLine = startLine, StartColumn = startColumn, EndLine = endLine, EndColumn = endColumn,
        });
    }

    /// <summary>
    /// The `}` that ends a block: a `nop` of its own, so that the debugger can stop there (and a breakpoint can be put there), where the
    /// code that comes next (the destruction of the variables of the block, or the end of the function) is. The `nop` takes what comes after it.
    /// </summary>
    private void MarkEndOfBlock(SourceLocation brace)
    {
        var index = _il.Body.Instructions.Count;
        _il.Emit(OpCodes.Nop);
        MarkStatement(index, brace);
    }

    /// <summary>The `}` where the code that comes next starts, as that of a `catch` (its block is left with a `break` that goes there).</summary>
    private void MarkEndOfBlockAt(Instruction label, SourceLocation brace)
    {
        var code = _il.Body.Instructions;
        var index = code.IndexOf(label);
        if (index >= 0) MarkStatement(index, brace);
    }

    /// <summary>Code that the programmer did not write: the debugger goes through it without stopping.</summary>
    /// <summary>
    /// Puts a label where the flow of a statement comes together (the end of an `if`, of a loop, the `else`). The `}` before it is a stop
    /// only when the block was run, and a jump over the block lands here: it is not part of the stop of the `}`.
    /// </summary>
    private void AppendJoin(Instruction label)
    {
        _il.Append(label);
        MarkHidden(_il.Body.Instructions.Count - 1);
    }

    private void MarkHidden(int index)
    {
        var code = _il.Body.Instructions;
        if (index < 0 || index >= code.Count || _function.Body == null || _owner.DocumentFor(_function.Body.location.filePath) is not { } document) return;

        AddMark(index, new SequencePoint(code[index], document) { StartLine = 0xFEEFEE, EndLine = 0xFEEFEE, StartColumn = 0, EndColumn = 0 });
    }

    private void AddMark(int index, SequencePoint point)
    {
        // Two statements that start at the same instruction: the one that is marked first (the one inside) is the one the debugger knows.
        if (_marks.Any(mark => mark.Index == index)) return;
        _marks.Add((index, _il.Body.Instructions[index], point));
    }

    /// <summary>
    /// What is known when the code of the function is complete: the marks in the order of the code (those of an instruction that was taken away
    /// are not kept), where each block ends and the scope of the function.
    /// </summary>
    private void FinishDebugInformation()
    {
        var code = _il.Body.Instructions;
        if (code.Count == 0) return;

        var information = _method.DebugInformation;
        var present = new HashSet<Instruction>(code);

        foreach (var (_, _, point) in _marks.Where(mark => present.Contains(mark.Anchor)).OrderBy(mark => mark.Index))
            information.SequencePoints.Add(point);

        foreach (var (scope, last) in _openScopes)
        {
            var after = present.Contains(last) ? last.Next : null;
            scope.End = after != null ? new InstructionOffset(after) : default;
        }

        // The scope of the function is the whole of its code, and has the blocks (and the variables that are not in a block).
        if (_rootScope.Variables.Count > 0 || _rootScope.Children.Count > 0) information.Scope = BuildScope(_rootScope, code[0]);
    }
}
