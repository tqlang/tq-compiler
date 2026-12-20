using System.Text;
using Tqc.Backend.Rust.Ast;
using Tqc.Core;

namespace Tqc.Backend.Rust.Printer;

/// <summary>
/// Writes the AST as text. The line of each statement is recorded with the place of the Tq it came from, so an error of `rustc` in a line
/// can be given back to the source (`LineMap`, 1-based lines of the Rust file).
/// </summary>
public sealed class RsPrinter
{
    private readonly StringBuilder _text = new();
    private int _indent;
    private int _line = 1;

    /// <summary>For each line of the output that came from a place of the Tq: that place.</summary>
    public Dictionary<int, SourceLocation> LineMap { get; } = [];

    public string Text => _text.ToString();

    public static RsPrinter Print(RsCrate crate)
    {
        var printer = new RsPrinter();
        printer.Crate(crate);
        return printer;
    }

    private void Crate(RsCrate crate)
    {
        // Safe Rust only: if the program compiles like this, the borrow checker proved the memory of what the backend wrote.
        Line("#![forbid(unsafe_code)]");
        Line("#![allow(unused, non_snake_case, non_camel_case_types, non_upper_case_globals)]");
        foreach (var item in crate.Items)
        {
            Line();
            Item(item);
        }
    }

    private void Item(RsItem item)
    {
        switch (item)
        {
            case RsFn function:
                Function(function);
                break;

            case RsStruct @struct:
                if (@struct.Derives.Count > 0) Line($"#[derive({string.Join(", ", @struct.Derives)})]");
                Line($"struct {@struct.Name} {{", @struct.Origin);
                _indent++;
                foreach (var field in @struct.Fields) Line($"{field.Name}: {Type(field.Type)},");
                _indent--;
                Line("}");
                break;

            case RsImpl impl:
                Line(impl.Trait == null ? $"impl {impl.TypeName} {{" : $"impl {impl.Trait} for {impl.TypeName} {{");
                _indent++;
                for (var i = 0; i < impl.Functions.Count; i++)
                {
                    if (i > 0) Line();
                    Function(impl.Functions[i]);
                }
                _indent--;
                Line("}");
                break;
            default: throw new NotSupportedException(item.GetType().Name);
        }
    }

    private void Function(RsFn function)
    {
        var parameters = function.Parameters.Select(p => $"{(p.IsMutable ? "mut " : "")}{p.Name}: {Type(p.Type)}").ToList();
        if (function.Self != RsSelf.None) parameters.Insert(0, function.Self == RsSelf.RefMut ? "&mut self" : "&self");
        var returns = function.Return is null or RsUnitType ? "" : $" -> {Type(function.Return)}";
        Line($"{(function.IsPublic ? "pub " : "")}fn {function.Name}({string.Join(", ", parameters)}){returns} {{", function.Origin);
        Block(function.Body.Statements, closing: "}");
    }

    // ---- Statements

    private void Block(IReadOnlyList<RsStmt> statements, string closing)
    {
        _indent++;
        foreach (var statement in statements) Statement(statement);
        _indent--;
        Line(closing);
    }

    private void Statement(RsStmt statement)
    {
        switch (statement)
        {
            case RsLet let:
            {
                var type = let.Type != null ? $": {Type(let.Type)}" : "";
                var value = let.Value != null ? $" = {Expr(let.Value)}" : "";
                Line($"let {(let.IsMutable ? "mut " : "")}{let.Name}{type}{value};", let.Origin);
                break;
            }

            // A statement that is a block of its own (`if`, `while`, `for`) is written over many lines.
            case RsExprStmt { Expression: RsIf or RsWhile or RsFor or RsLoop or RsBlock or RsLabeledBlock } control:
                Control(control.Expression, control.Origin, tail: false);
                break;

            case RsExprStmt expression:
                Line(Expr(expression.Expression) + ";", expression.Origin);
                break;

            case RsTail { Expression: RsIf or RsWhile or RsFor or RsLoop or RsBlock or RsLabeledBlock } control:
                Control(control.Expression, control.Origin, tail: true);
                break;

            case RsTail tail:
                Line(Expr(tail.Expression), tail.Origin);
                break;

            default: throw new NotSupportedException(statement.GetType().Name);
        }
    }

    private void Control(RsExpr expression, SourceLocation? origin, bool tail)
    {
        switch (expression)
        {
            case RsIf @if:
                If(@if, origin, prefix: "");
                break;

            case RsWhile @while:
                Line($"{Label(@while.Label)}while {Expr(@while.Condition)} {{", origin);
                Block(@while.Body.Statements, "}");
                break;

            case RsFor @for:
                Line($"{Label(@for.Label)}for {@for.Pattern} in {Expr(@for.Iterable)} {{", origin);
                Block(@for.Body.Statements, "}");
                break;

            case RsLoop loop:
                Line($"{Label(loop.Label)}loop {{", origin);
                Block(loop.Body.Statements, "}");
                break;

            case RsBlock block:
                Line("{", origin);
                Block(block.Statements, "}");
                break;

            case RsLabeledBlock labeled:
                Line($"'{labeled.Label}: {{", origin);
                Block(labeled.Body.Statements, "}");
                break;
        }
    }

    private void If(RsIf @if, SourceLocation? origin, string prefix)
    {
        Line($"{prefix}if {Expr(@if.Condition)} {{", origin);
        _indent++;
        foreach (var statement in @if.Then.Statements) Statement(statement);
        _indent--;

        switch (@if.Else)
        {
            case null:
                Line("}");
                break;

            case RsIf elseIf:
                If(elseIf, null, prefix: "} else ");
                break;

            case RsBlock block:
                Line("} else {");
                Block(block.Statements, "}");
                break;
        }
    }

    private static string Label(string? label) => label == null ? "" : $"'{label}: ";

    // ---- Types and expressions

    private static string Type(RsType type) => type switch
    {
        RsPathType path => path.Name,
        RsArrayType array => $"[{Type(array.Element)}; {array.Length}]",
        RsUnitType => "()",
        RsRefType reference => $"&{(reference.IsMutable ? "mut " : "")}{Type(reference.Inner)}",
        _ => throw new NotSupportedException(type.GetType().Name),
    };

    /// <summary>An expression in a place where it is part of another one: what is not a single piece gets parentheses.</summary>
    private string Operand(RsExpr expression) => expression is RsBinary or RsUnary or RsCast or RsAssign or RsCompoundAssign or RsRange or RsRef
        ? $"({Expr(expression)})"
        : Expr(expression);

    private string Expr(RsExpr expression) => expression switch
    {
        RsLit literal => literal.Text,
        RsName name => name.Name,
        RsBinary binary => $"{Operand(binary.Left)} {binary.Operator} {Operand(binary.Right)}",
        RsUnary unary => $"{unary.Operator}{Operand(unary.Operand)}",
        RsCast cast => $"{Operand(cast.Value)} as {Type(cast.Type)}",
        RsCall call => $"{Operand(call.Callee)}({string.Join(", ", call.Arguments.Select(Expr))})",
        RsMethodCall call => $"{Operand(call.Receiver)}.{call.Method}({string.Join(", ", call.Arguments.Select(Expr))})",
        RsAssign assign => $"{Expr(assign.Target)} = {Expr(assign.Value)}",
        RsCompoundAssign assign => $"{Expr(assign.Target)} {assign.Operator} {Expr(assign.Value)}",
        RsFieldAccess access => $"{Operand(access.Target)}.{access.Name}",
        RsStructLit literal => $"{literal.Type} {{ {string.Join(", ", literal.Fields.Select(f => $"{f.Name}: {Expr(f.Value)}"))} }}",
        RsIndexExpr index => $"{Operand(index.Target)}[{Expr(index.Index)}]",
        RsArrayRepeat repeat => $"[{Expr(repeat.Value)}; {repeat.Length}]",
        RsArrayLit array => $"[{string.Join(", ", array.Elements.Select(Expr))}]",
        RsRange range => $"{(range.From == null ? "" : Operand(range.From))}{(range.Inclusive ? "..=" : "..")}{(range.To == null ? "" : Operand(range.To))}",
        RsRef reference => $"&{(reference.IsMutable ? "mut " : "")}{Operand(reference.Operand)}",
        RsMacro macro => $"{macro.Name}!({string.Join(", ", macro.Arguments.Select(Expr))})",
        RsBreak @break => "break" + (@break.Label != null ? $" '{@break.Label}" : "") + (@break.Value != null ? $" {Expr(@break.Value)}" : ""),
        RsContinue @continue => "continue" + (@continue.Label != null ? $" '{@continue.Label}" : ""),
        RsReturn @return => @return.Value == null ? "return" : $"return {Expr(@return.Value)}",
        // An `if` or a block inside an expression is written on one line.
        RsIf @if => InlineIf(@if),
        RsBlock block => $"{{ {string.Join(" ", block.Statements.Select(Inline))} }}",
        _ => throw new NotSupportedException(expression.GetType().Name),
    };

    private string InlineIf(RsIf @if) =>
        $"if {Expr(@if.Condition)} {Expr(@if.Then)}" + (@if.Else == null ? "" : $" else {Expr(@if.Else)}");

    private string Inline(RsStmt statement) => statement switch
    {
        RsLet let => $"let {(let.IsMutable ? "mut " : "")}{let.Name}{(let.Type != null ? $": {Type(let.Type)}" : "")}{(let.Value != null ? $" = {Expr(let.Value)}" : "")};",
        RsExprStmt expression => Expr(expression.Expression) + ";",
        RsTail tail => Expr(tail.Expression),
        _ => throw new NotSupportedException(statement.GetType().Name),
    };

    // ---- Output

    private void Line(string text = "", SourceLocation? origin = null)
    {
        if (origin is { } place) LineMap[_line] = place;
        if (text.Length > 0) _text.Append(' ', _indent * 4).Append(text);
        _text.Append('\n');
        _line++;
    }
}
