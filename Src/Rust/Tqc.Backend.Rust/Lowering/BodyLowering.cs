using Tqc.Backend.Rust.Ast;
using Tqc.Core;
using Tqc.Diagnostics;
using Tqc.IR;
using Tqc.IR.Nodes;
using Tqc.IR.ProgramMembers.Tq;
using Tqc.IR.References;

namespace Tqc.Backend.Rust.Lowering;

/// <summary>One function: its parameters and its statements.</summary>
internal sealed class BodyLowering(ModuleLowering owner, TqModule module, TqFunction function, DiagnosticBag diagnostics)
{
    private TypeTable Types => module.Types;

    /// <summary>The variables that something writes to: they are `mut` in Rust.</summary>
    private readonly HashSet<object> _mutated = new(ReferenceEqualityComparer.Instance);

    /// <summary>The loops that are open: where `continue` goes (a label to leave the body of a loop that has a step).</summary>
    private readonly List<(string? ContinueLabel, string? BreakLabel)> _loops = [];
    private int _labels;

    private sealed class Unsupported(string message, SourceLocation location) : Exception(message)
    {
        public SourceLocation Location { get; } = location;
    }

    public RsFn? Lower(string name)
    {
        if (function.Body == null) return null;

        try
        {
            ScanWrites(function.Body);

            var parameters = new List<RsParam>();
            foreach (var parameter in function.Parameters ?? [])
            {
                var type = TypeLowering.Lower(TypeExpressions.Raw(parameter.Type))
                           ?? throw new Unsupported($"The type '{TypeExpressions.Raw(parameter.Type)}' of the parameter '{parameter.Name}' cannot be written for Rust yet", function.SourceLocation);
                parameters.Add(new RsParam(TypeLowering.Identifier(parameter.Name), type, _mutated.Contains(parameter)));
            }

            RsType? returns = null;
            if (function.ReturnType != null)
            {
                var raw = TypeExpressions.Raw(function.ReturnType);
                returns = TypeLowering.Lower(raw) ?? throw new Unsupported($"The return type '{raw}' cannot be written for Rust yet", function.SourceLocation);
            }

            var statements = new List<RsStmt>();
            foreach (var statement in function.Body.Children) Statement(statement, statements);
            return new RsFn(name, parameters, returns, new RsBlock(statements), IsPublic: false, function.SourceLocation);
        }
        catch (Unsupported unsupported)
        {
            diagnostics.ReportError(new RustBackendError(unsupported.Message, unsupported.Location));
            return null;
        }
    }

    // ---- Which variables are written

    private void ScanWrites(IrNode node)
    {
        switch (node)
        {
            case IrAssign assign:
                MarkWritten(assign.Target, declaration: true);
                break;
            case IrUnary { Operator: UnaryOperator.Increment or UnaryOperator.Decrement } step:
                MarkWritten(step.Operand, declaration: false);
                break;
        }

        foreach (var child in Children(node)) ScanWrites(child);
    }

    private IEnumerable<IrNode> Children(IrNode node) => node switch
    {
        IrBody body => body.Children,
        _ => Tqc.Backend.Rust.Lowering.IrChildren.Of(node),
    };

    private void MarkWritten(IrExpression target, bool declaration)
    {
        switch (target)
        {
            // `let x = value` is the declaration: it does not make `x` mutable.
            case IrLocal when declaration:
                break;
            case IrLocal local:
                _mutated.Add(local);
                break;
            case IrReference { Reference: LocalReference named }:
                _mutated.Add(named.Local);
                break;
            case IrReference { Reference: ParameterReference parameter }:
                _mutated.Add(parameter.Parameter);
                break;
            case IrIndex index:
                MarkWritten(index.Target, declaration: false);
                break;
        }
    }

    /// <summary>A local that is declared with its value and written again later is `mut`; one that is declared and then written once is not.</summary>
    private bool IsMutable(IrLocal local) => _mutated.Contains(local);

    // ---- Statements

    private void Statement(IrNode node, List<RsStmt> output)
    {
        switch (node)
        {
            case IrBody body:
                output.Add(new RsExprStmt(Block(body.Children), body.Location));
                break;

            case IrExpressionStatement { Expression: var expression } statement:
                ExpressionStatement(expression, statement.Location, output);
                break;

            // Written as an expression by the type checker (`let x = value`, `x = value`, calls, `let T x`).
            case IrExpression expression:
                ExpressionStatement(expression, expression.Location, output);
                break;

            case IrReturnStatement { Throws: true } @throw:
                throw new Unsupported("`throw` cannot be written for Rust yet (phase 5 of the plan)", @throw.Location);

            case IrReturnStatement { Cleanup.Length: > 0 } cleaned:
                throw new Unsupported("A return that destroys variables cannot be written for Rust yet (phase 2 of the plan)", cleaned.Location);

            case IrReturnStatement @return:
                output.Add(new RsExprStmt(new RsReturn(@return.ReturnValue == null ? null : Value(@return.ReturnValue)), @return.Location));
                break;

            case IrIf @if:
                output.Add(new RsExprStmt(If(@if), @if.Location));
                break;

            case IrWhile @while:
                While(@while, output);
                break;

            case IrFor @for:
                For(@for, output);
                break;

            case IrBreak { Cleanup.Length: > 0 } or IrBreak { Value: not null }:
                throw new Unsupported("This `break` cannot be written for Rust yet", ((IrBreak)node).Location);

            case IrBreak @break:
                output.Add(new RsExprStmt(new RsBreak(_loops.Count > 0 ? _loops[^1].BreakLabel : null), @break.Location));
                break;

            case IrContinue { Cleanup.Length: > 0 } cleanedContinue:
                throw new Unsupported("This `continue` cannot be written for Rust yet", cleanedContinue.Location);

            case IrContinue @continue:
                output.Add(new RsExprStmt(_loops.Count > 0 && _loops[^1].ContinueLabel is { } label ? new RsBreak(label) : new RsContinue(), @continue.Location));
                break;

            default:
                throw new Unsupported($"A {node.GetType().Name} cannot be written for Rust yet", Where(node));
        }
    }

    private static SourceLocation Where(IrNode node) => node switch
    {
        IrStatement statement => statement.Location,
        IrExpression expression => expression.Location,
        _ => node.location,
    };

    private RsBlock Block(IEnumerable<IrNode> children)
    {
        var statements = new List<RsStmt>();
        foreach (var child in children) Statement(child, statements);
        return new RsBlock(statements);
    }

    private RsBlock BlockOf(IrStatement statement) => statement is IrBody body ? Block(body.Children) : Block([statement]);

    private void ExpressionStatement(IrExpression expression, SourceLocation location, List<RsStmt> output)
    {
        switch (expression)
        {
            // `let x = value`
            case IrAssign { Target: IrLocal local } declaration:
                output.Add(new RsLet(TypeLowering.Identifier(local.name), LocalType(local), Value(declaration.Source), IsMutable(local), location));
                break;

            // `let T x = ∅`: the variable waits for its value.
            case IrLocal { IsUndefined: true } local:
                output.Add(new RsLet(TypeLowering.Identifier(local.name), LocalType(local), null, IsMutable(local), location));
                break;

            case IrLocal local:
                throw new Unsupported($"The declaration of '{local.name}' has no value", location);

            case IrAssign assign:
                output.Add(new RsExprStmt(new RsAssign(Target(assign.Target), Value(assign.Source)), location));
                break;

            case IrUnary { Operator: UnaryOperator.Increment or UnaryOperator.Decrement } step:
                output.Add(new RsExprStmt(new RsCompoundAssign(step.Operator == UnaryOperator.Increment ? "+=" : "-=", Target(step.Operand), new RsLit("1")), location));
                break;

            default:
                output.Add(new RsExprStmt(Value(expression), location));
                break;
        }
    }

    private RsType? LocalType(IrLocal local) =>
        TypeLowering.Lower(Types.Get(local)) ?? throw new Unsupported($"The type '{Types.Get(local)?.ToString() ?? "?"}' of '{local.name}' cannot be written for Rust yet", local.Location);

    private RsExpr If(IrIf @if) =>
        new RsIf(Value(@if.Condition), BlockOf(@if.Then), @if.Else switch
        {
            null => null,
            IrIf elseIf => If(elseIf),
            var other => BlockOf(other),
        });

    /// <summary>
    /// `while`: with a step, `continue` must run it, so the body is a labeled block that `continue` leaves.
    /// </summary>
    private void While(IrWhile @while, List<RsStmt> output)
    {
        var inner = new List<RsStmt>();
        if (@while.Declaration != null) ExpressionStatement(@while.Declaration, @while.Location, inner);

        if (@while.Step == null)
        {
            _loops.Add((null, null));
            var body = BlockOf(@while.Body);
            _loops.RemoveAt(_loops.Count - 1);
            inner.Add(new RsExprStmt(new RsWhile(Value(@while.Condition), body), @while.Location));
        }
        else
        {
            var label = $"c{_labels++}";
            _loops.Add((label, null));
            var body = BlockOf(@while.Body);
            _loops.RemoveAt(_loops.Count - 1);

            var turn = new List<RsStmt>
            {
                new RsExprStmt(new RsIf(new RsUnary("!", Value(@while.Condition)), new RsBlock([new RsExprStmt(new RsBreak())]), null)),
                new RsExprStmt(new RsLabeledBlock(label, body)),
            };
            ExpressionStatement(@while.Step, @while.Location, turn);
            inner.Add(new RsExprStmt(new RsLoop(new RsBlock(turn)), @while.Location));
        }

        // The declaration of a `while` lives only in it.
        output.Add(@while.Declaration == null ? inner[^1] : new RsExprStmt(new RsBlock(inner), @while.Location));
    }

    private void For(IrFor @for, List<RsStmt> output)
    {
        var itemName = TypeLowering.Identifier(@for.Item.name);
        RsExpr iterable;

        switch (@for.Collection)
        {
            case IrRange { From: var from, To: var to, Step: null }:
                iterable = new RsRange(from == null ? new RsLit("0") : Value(from), to == null ? throw new Unsupported("A range with no end cannot be written for Rust yet", @for.Location) : Value(to));
                break;

            case var collection when Types.Get(collection) is ArrayTypeRef { Element: var element } && TypeLowering.PrimitiveName(element) != null:
                iterable = Value(collection);
                break;

            default:
                throw new Unsupported("This `for` cannot be written for Rust yet", @for.Location);
        }

        var pattern = itemName;
        if (@for.Index != null)
        {
            iterable = new RsMethodCall(iterable, "enumerate", []);
            pattern = $"({TypeLowering.Identifier(@for.Index.name)}, {itemName})";
        }

        _loops.Add((null, null));
        var body = BlockOf(@for.Body);
        _loops.RemoveAt(_loops.Count - 1);
        output.Add(new RsExprStmt(new RsFor(pattern, iterable, body), @for.Location));
    }

    // ---- Expressions

    private RsExpr Target(IrExpression target) => target switch
    {
        IrReference or IrIndex => Value(target),
        _ => throw new Unsupported($"Writing to a {target.GetType().Name} cannot be written for Rust yet", target.Location),
    };

    private RsExpr Value(IrExpression expression)
    {
        switch (expression)
        {
            case IrComptimeInt integer:
                return new RsLit(Literal(integer.BigInteger.ToString(), expression));

            case IrComptimeDecimal decimalValue:
            {
                var text = decimalValue.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return new RsLit(Literal(text.Contains('.') ? text : text + ".0", expression));
            }

            case IrComptimeBool boolean:
                return new RsLit(boolean.Value ? "true" : "false");

            case IrReference { Reference: LocalReference local }:
                return new RsName(TypeLowering.Identifier(local.Local.name));

            case IrReference { Reference: ParameterReference parameter }:
                return new RsName(TypeLowering.Identifier(parameter.Parameter.Name));

            case IrConvert convert:
                return Convert(convert);

            case IrBinary binary:
                return Binary(binary);

            case IrLogical logical:
                return new RsBinary(logical.IsAnd ? "&&" : "||", Value(logical.Left), Value(logical.Right));

            case IrConditional conditional:
                return new RsIf(Value(conditional.Condition), new RsBlock([new RsTail(Value(conditional.Then))]), new RsBlock([new RsTail(Value(conditional.Else))]));

            case IrUnary { Operator: UnaryOperator.Not or UnaryOperator.BitNot } not:
                return new RsUnary("!", Value(not.Operand));

            case IrUnary { Operator: UnaryOperator.Negate } negate:
                return new RsUnary("-", Value(negate.Operand));

            case IrCall call:
                return Call(call);

            case IrIndex { Indices.Length: 1 } index when Types.Get(index.Target) is ArrayTypeRef:
                return new RsIndexExpr(Value(index.Target), new RsCast(Value(index.Indices[0]), new RsPathType("usize")));

            case IrArray array:
                return new RsArrayLit(array.Elements.Select(Value).ToArray());

            case IrAssign assign:
                return new RsAssign(Target(assign.Target), Value(assign.Source));

            default:
                throw new Unsupported($"A {expression.GetType().Name} cannot be written for Rust yet", expression.Location);
        }
    }

    /// <summary>A number with the type the type checker gave it, when it is a primitive: `1_i32`.</summary>
    private string Literal(string text, IrExpression expression) =>
        Types.Get(expression) is { } type && TypeLowering.PrimitiveName(type) is { } name ? $"{text}_{name}" : text;

    private RsExpr Convert(IrConvert convert)
    {
        var to = Types.Get(convert);
        var from = Types.Get(convert.Expression);
        var toName = to == null ? null : TypeLowering.PrimitiveName(to);

        // A number written in the code takes its type.
        if (convert.Expression is IrComptimeInt or IrComptimeDecimal && toName != null)
        {
            var literal = convert.Expression is IrComptimeInt integer
                ? integer.BigInteger.ToString()
                : ((IrComptimeDecimal)convert.Expression).Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (toName is "f32" or "f64" && !literal.Contains('.')) literal += ".0";
            return new RsLit($"{literal}_{toName}");
        }

        if (toName != null && from != null && TypeLowering.PrimitiveName(from) is { } fromName)
            return fromName == toName ? Value(convert.Expression) : new RsCast(Value(convert.Expression), new RsPathType(toName));

        // The same type under another name (an array to an array, for instance).
        if (to != null && from != null && to.Equals(from)) return Value(convert.Expression);

        throw new Unsupported($"The conversion of '{from?.ToString() ?? "?"}' to '{to?.ToString() ?? "?"}' cannot be written for Rust yet", convert.Location);
    }

    private RsExpr Binary(IrBinary binary)
    {
        var left = Value(binary.Left);
        var right = Value(binary.Right);

        string? @operator = binary.Operator switch
        {
            BinaryOperator.Add or BinaryOperator.Sub or BinaryOperator.Mul => binary.Operator switch
            {
                BinaryOperator.Add => "+", BinaryOperator.Sub => "-", _ => "*",
            },
            BinaryOperator.Div => "/",
            BinaryOperator.Rest => "%",
            BinaryOperator.BitAnd => "&",
            BinaryOperator.BitOr => "|",
            BinaryOperator.BitXor => "^",
            BinaryOperator.Equal or BinaryOperator.ExactEqual => "==",
            BinaryOperator.NotEqual or BinaryOperator.NotExactEqual => "!=",
            BinaryOperator.Less => "<",
            BinaryOperator.Greater => ">",
            BinaryOperator.LessEqual => "<=",
            BinaryOperator.GreaterEqual => ">=",
            _ => null,
        };
        if (@operator != null) return new RsBinary(@operator, left, right);

        // The operators that wrap on overflow are methods of the integers.
        var method = binary.Operator switch
        {
            BinaryOperator.AddWrap => "wrapping_add",
            BinaryOperator.SubWrap => "wrapping_sub",
            BinaryOperator.MulWrap => "wrapping_mul",
            _ => null,
        };
        if (method != null) return new RsMethodCall(left, method, [right]);

        // A shift takes the amount as a `u32`.
        if (binary.Operator is BinaryOperator.ShiftLeft or BinaryOperator.ShiftRight)
            return new RsBinary(binary.Operator == BinaryOperator.ShiftLeft ? "<<" : ">>", left, new RsCast(right, new RsPathType("u32")));

        throw new Unsupported($"The operator '{binary.Operator}' cannot be written for Rust yet", binary.Location);
    }

    private RsExpr Call(IrCall call)
    {
        if (call.callee is not IrReference { Reference: FunctionTypeReference { Function: TqFunction target } } || !owner.Knows(target))
            throw new Unsupported("Only the calls to the functions of the module can be written for Rust yet", call.Location);

        return new RsCall(new RsName(owner.NameOf(target)), call.ArgumentsList.arguments.Select(Value).ToArray());
    }
}
