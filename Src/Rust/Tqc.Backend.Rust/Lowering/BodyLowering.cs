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

    /// <summary>
    /// `let h = g` of a struct that is not `Copy`: in Tq `h` is another name for `g`, so it is a reference to it in Rust (`&amp;g`, `&amp;mut g` when
    /// something is written through it). The place it names is the value.
    /// </summary>
    private readonly Dictionary<object, IrExpression> _aliases = new(ReferenceEqualityComparer.Instance);

    /// <summary>The loops that are open: where `continue` goes (a label to leave the body of a loop that has a step).</summary>
    private readonly List<(string? ContinueLabel, string? BreakLabel)> _loops = [];
    private int _labels;

    private sealed class Unsupported(string message, SourceLocation location) : Exception(message)
    {
        public SourceLocation Location { get; } = location;
    }

    /// <summary>`self` in a method, `this` in a constructor: what the fields of the implicit receiver are read from.</summary>
    private string _receiver = "self";
    private bool _inConstructor;

    /// <summary>Whether the function writes to a field of its receiver, or calls something that does: its `self` is `&mut self`.</summary>
    public bool SelfMutated { get; private set; }

    /// <summary>Whether the parameter is written to (directly or through a callee): a struct passed by reference is then `&mut`.</summary>
    public bool ParameterMutated(int index) => function.Parameters is { } parameters && index < parameters.Length && _mutated.Contains(parameters[index]);

    /// <summary>Finds what the function writes to. Run until nothing changes: a call depends on what the callee writes to.</summary>
    public bool Prepare()
    {
        var before = _mutated.Count + (SelfMutated ? 1 : 0);
        if (function.Body != null) ScanWrites(function.Body);
        return _mutated.Count + (SelfMutated ? 1 : 0) != before;
    }

    public RsFn? Lower(string name) => Build(name, RsSelf.None, constructor: null);

    /// <summary>A function of a struct: a static one has no `self`; the others read it by `&amp;self`, or `&amp;mut self` if they write to it.</summary>
    public RsFn? LowerMethod(string name, bool forceMutable = false) =>
        Build(name, function.IsStatic ? RsSelf.None : forceMutable || SelfMutated ? RsSelf.RefMut : RsSelf.Ref, constructor: null);

    public RsFn? LowerConstructor(string name, string structName, IReadOnlyList<TqField> fields) =>
        Build(name, RsSelf.None, (structName, fields));

    private RsFn? Build(string name, RsSelf self, (string Struct, IReadOnlyList<TqField> Fields)? constructor)
    {
        if (function.Body == null) return null;

        try
        {
            _inConstructor = constructor != null;
            _receiver = _inConstructor ? "this" : "self";

            var parameters = new List<RsParam>();
            foreach (var parameter in function.Parameters ?? [])
            {
                var raw = TypeExpressions.Raw(parameter.Type);
                var type = owner.LowerType(raw)
                           ?? throw new Unsupported($"The type '{raw}' of the parameter '{parameter.Name}' cannot be written for Rust yet", function.SourceLocation);

                // A struct that is not `Copy` is lent: a copy of it in Tq is a move here.
                if (IsLent(raw)) parameters.Add(new RsParam(TypeLowering.Identifier(parameter.Name), new RsRefType(type, _mutated.Contains(parameter))));
                else parameters.Add(new RsParam(TypeLowering.Identifier(parameter.Name), type, _mutated.Contains(parameter)));
            }

            RsType? returns = null;
            if (constructor != null) returns = new RsPathType(constructor.Value.Struct);
            else if (function.ReturnType != null)
            {
                var raw = TypeExpressions.Raw(function.ReturnType);
                returns = owner.LowerType(raw) ?? throw new Unsupported($"The return type '{raw}' cannot be written for Rust yet", function.SourceLocation);
            }

            var statements = new List<RsStmt>();
            if (constructor != null)
                statements.Add(new RsLet("this", null, new RsStructLit(constructor.Value.Struct, constructor.Value.Fields.Select(field => (TypeLowering.Identifier(field.Name), FieldValue(field))).ToList()), true));

            foreach (var statement in function.Body.Children) Statement(statement, statements);
            if (constructor != null) statements.Add(new RsTail(new RsName("this")));
            return new RsFn(name, parameters, returns, new RsBlock(statements), IsPublic: false, function.SourceLocation, self);
        }
        catch (Unsupported unsupported)
        {
            diagnostics.ReportError(new RustBackendError(unsupported.Message, unsupported.Location));
            return null;
        }
    }

    private bool IsLentType(ITypeRef? type) => type != null && IsLent(type);

    /// <summary>A thing that has an address: a variable, a field, an element.</summary>
    private static bool IsPlace(IrExpression expression) => expression switch
    {
        IrReference { Reference: LocalReference or ParameterReference or FieldReference } => true,
        IrAccess { access.Reference: FieldReference } => true,
        IrIndex => true,
        _ => false,
    };

    /// <summary>A variable that is a reference in Rust: a struct parameter that is lent, or an alias.</summary>
    private bool IsReferenceVariable(IrExpression expression) => expression switch
    {
        IrReference { Reference: ParameterReference parameter } => IsLent(TypeExpressions.Raw(parameter.Parameter.Type)),
        IrReference { Reference: LocalReference local } => _aliases.ContainsKey(local.Local),
        _ => false,
    };

    /// <summary>`&amp;place`, `&amp;mut place`; a name that is a reference already is borrowed again (`&amp;*r`).</summary>
    private RsExpr Borrow(IrExpression place, bool mutable) =>
        new RsRef(IsReferenceVariable(place) ? new RsUnary("*", Value(place)) : Value(place), mutable);

    /// <summary>
    /// The value of an expression that is kept or given away by value. A struct that is read from a place that is only borrowed (a parameter,
    /// an alias, a field) is a copy in Tq: `.clone()` in Rust. One that is a variable the function owns is moved.
    /// </summary>
    private RsExpr Owned(IrExpression expression)
    {
        var value = Value(expression);
        if (!IsLentType(Types.Get(expression)) || !IsPlace(expression)) return value;
        return expression is IrReference { Reference: LocalReference local } && !_aliases.ContainsKey(local.Local)
            ? value
            : new RsMethodCall(value, "clone", []);
    }

    private bool IsLent(ITypeRef type) => type is StructTypeReference { Struct: TqStruct } && !owner.IsCopy(type);

    /// <summary>The value a field has in a new instance: the one written for it, or zero.</summary>
    public RsExpr FieldValue(TqField field)
    {
        try
        {
            if (field.Value != null) return Value(field.Value);
            var type = ModuleLowering.FieldType(field) ?? throw new Unsupported($"The type of the field '{field.Name}' cannot be written for Rust yet", field.SourceLocation);
            return Zero(type, field.SourceLocation);
        }
        catch (Unsupported unsupported)
        {
            diagnostics.ReportError(new RustBackendError(unsupported.Message, unsupported.Location));
            return new RsLit("0");
        }
    }

    private RsExpr Zero(ITypeRef type, SourceLocation location)
    {
        if (TypeLowering.PrimitiveName(type) is { } name)
            return new RsLit(name == "bool" ? "false" : name[0] == 'f' ? $"0.0_{name}" : $"0_{name}");

        return type switch
        {
            ArrayTypeRef array => new RsArrayRepeat(Zero(array.Element, location), array.Length),
            StructTypeReference { Struct: TqStruct { Constructors.Count: 0 } inner } when owner.NameOf(inner) is { } structName => new RsCall(new RsName($"{structName}::new"), []),
            _ => throw new Unsupported($"A field of the type '{type}' has no value to start with in Rust yet", location),
        };
    }

    // ---- Which variables are written

    private void ScanWrites(IrNode node)
    {
        switch (node)
        {
            case IrAssign { Target: IrLocal alias, Source: var source } when IsLentType(Types.Get(alias)) && IsPlace(source):
                _aliases[alias] = source;
                break;
            case IrAssign assign:
                MarkWritten(assign.Target, declaration: true);
                break;
            case IrUnary { Operator: UnaryOperator.Increment or UnaryOperator.Decrement } step:
                MarkWritten(step.Operand, declaration: false);
                break;
            case IrCall call:
                ScanCall(call);
                break;
            case IrNew { Constructor: TqFunction constructor } created:
                ScanArguments(constructor, created.ArgumentsList.arguments);
                break;
        }

        foreach (var child in Children(node)) ScanWrites(child);
    }

    /// <summary>The function and the receiver of a call: `f(x)`, `this.f(x)` (receiver null: the implicit `this`), `value.f(x)`, `Type.f(x)` (static).</summary>
    private static (TqFunction Function, IrExpression? Receiver, bool Implicit)? Target(IrCall call) => call.callee switch
    {
        IrReference { Reference: FunctionTypeReference { Function: TqFunction target } } => (target, null, true),
        IrAccess { access.Reference: FunctionTypeReference { Function: TqFunction target }, baseExpr: var receiver } => (target, receiver, false),
        _ => null,
    };

    private void ScanCall(IrCall call)
    {
        if (Target(call) is not { } found) return;
        var (target, receiver, isImplicit) = found;

        if (!target.IsStatic && target.Owner != null && owner.BodyOf(target) is { SelfMutated: true })
        {
            if (isImplicit) SelfMutated = true;
            else MarkWritten(receiver!, declaration: false);
        }

        ScanArguments(target, call.ArgumentsList.arguments);
    }

    private void ScanArguments(TqFunction target, IrExpression[] arguments)
    {
        if (owner.BodyOf(target) is not { } callee) return;
        for (var i = 0; i < arguments.Length && i < (target.Parameters?.Length ?? 0); i++)
            if (callee.ParameterMutated(i) && IsLent(TypeExpressions.Raw(target.Parameters![i].Type)))
                MarkWritten(arguments[i], declaration: false);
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
                if (_aliases.TryGetValue(local, out var aliased)) MarkWritten(aliased, declaration: false);
                break;
            case IrReference { Reference: LocalReference named }:
                _mutated.Add(named.Local);
                // Writing through a name is writing to what it names.
                if (_aliases.TryGetValue(named.Local, out var named2)) MarkWritten(named2, declaration: false);
                break;
            case IrReference { Reference: ParameterReference parameter }:
                _mutated.Add(parameter.Parameter);
                break;
            case IrIndex index:
                MarkWritten(index.Target, declaration: false);
                break;
            case IrAccess access:
                MarkWritten(access.baseExpr, declaration: false);
                break;
            case IrReference { Reference: FieldReference or ThisReference }:
                SelfMutated = true;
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

            case IrReturnStatement @return:
            {
                var result = @return.ReturnValue == null ? (_inConstructor ? new RsName("this") : null) : Owned(@return.ReturnValue);
                var cleanup = new List<RsStmt>();
                foreach (var step in @return.Cleanup ?? []) Statement(step, cleanup);

                // What is returned is worked out before the temporaries go.
                if (cleanup.Count > 0 && result != null)
                {
                    output.Add(new RsLet("__result", null, result, false, @return.Location));
                    result = new RsName("__result");
                }

                output.AddRange(cleanup);
                output.Add(new RsExprStmt(new RsReturn(result), @return.Location));
                break;
            }

            // The destruction the compiler adds where a variable goes out of scope is Rust's own (`Drop`, where the value is not moved): only the
            // temporaries, which Tq destroys at the end of the statement, are dropped by hand. A variable that must have a value is checked by `rustc`.
            case IrDestroy { RequireValue: true }:
                break;

            case IrDestroy { Variable: var variable }:
                if (VariableName(variable) is { } destroyed && destroyed.StartsWith("__temporary", StringComparison.Ordinal))
                    output.Add(new RsExprStmt(new RsCall(new RsName("drop"), [new RsName(TypeLowering.Identifier(destroyed))]), Where(node)));
                break;

            case IrDelete delete:
                output.Add(new RsExprStmt(new RsCall(new RsName("drop"), [Value(delete.Operand)]), delete.Location));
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

            case IrBreak { Value: not null }:
                throw new Unsupported("This `break` cannot be written for Rust yet", ((IrBreak)node).Location);

            case IrBreak @break:
                foreach (var step in @break.Cleanup ?? []) Statement(step, output);
                output.Add(new RsExprStmt(new RsBreak(_loops.Count > 0 ? _loops[^1].BreakLabel : null), @break.Location));
                break;

            case IrContinue @continue:
                foreach (var step in @continue.Cleanup ?? []) Statement(step, output);
                output.Add(new RsExprStmt(_loops.Count > 0 && _loops[^1].ContinueLabel is { } label ? new RsBreak(label) : new RsContinue(), @continue.Location));
                break;

            default:
                throw new Unsupported($"A {node.GetType().Name} cannot be written for Rust yet", Where(node));
        }
    }

    private static string? VariableName(IrExpression variable) => variable switch
    {
        IrLocal local => local.name,
        IrReference { Reference: LocalReference local } => local.Local.name,
        _ => null,
    };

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
            // `let h = g`: another name for `g`.
            case IrAssign { Target: IrLocal alias, Source: var source } when _aliases.ContainsKey(alias):
                output.Add(new RsLet(TypeLowering.Identifier(alias.name), null, Borrow(source, _mutated.Contains(alias)), false, location));
                break;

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
                output.Add(new RsExprStmt(new RsAssign(Target(assign.Target), Owned(assign.Source)), location));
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
        owner.LowerType(Types.Get(local)) ?? throw new Unsupported($"The type '{Types.Get(local)?.ToString() ?? "?"}' of '{local.name}' cannot be written for Rust yet", local.Location);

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
        IrReference or IrIndex or IrAccess => Value(target),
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

            // A field of the implicit `this`.
            case IrReference { Reference: FieldReference field }:
                return new RsFieldAccess(new RsName(_receiver), TypeLowering.Identifier(field.Field.Name));

            case IrReference { Reference: ThisReference }:
                return new RsName(_receiver);

            case IrAccess { access.Reference: FieldReference field } access:
                return new RsFieldAccess(Value(access.baseExpr), TypeLowering.Identifier(field.Field.Name));

            case IrNew created:
                return New(created);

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
                return new RsAssign(Target(assign.Target), Owned(assign.Source));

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

    /// <summary>The arguments of a call: a struct that is not `Copy` is lent (`&amp;x`, `&amp;mut x`), the rest is passed as it is.</summary>
    private RsExpr[] Arguments(TqFunction target, IrExpression[] arguments)
    {
        var lowered = new RsExpr[arguments.Length];
        for (var i = 0; i < arguments.Length; i++)
        {
            var value = Value(arguments[i]);
            var lent = i < (target.Parameters?.Length ?? 0) && IsLent(TypeExpressions.Raw(target.Parameters![i].Type));

            // A parameter that is already a reference is passed on as it is.
            var alreadyLent = IsReferenceVariable(arguments[i]);
            if (lent && !alreadyLent) value = new RsRef(value, owner.BodyOf(target)?.ParameterMutated(i) == true);
            lowered[i] = value;
        }

        return lowered;
    }

    private RsExpr New(IrNew created)
    {
        if (created.Constructor is not TqFunction constructor || constructor.Owner is not TqStruct @struct || owner.NameOf(@struct) is not { } name)
        {
            // A struct with no constructor of its own: `new T()` gives its default.
            if (created.Constructor == null && Types.Get(created) is StructTypeReference { Struct: TqStruct { Constructors.Count: 0 } plain } && owner.NameOf(plain) is { } plainName)
                return new RsCall(new RsName($"{plainName}::new"), []);

            throw new Unsupported("This `new` cannot be written for Rust yet", created.Location);
        }

        var index = @struct.Constructors.ToList().IndexOf((TqConstructor)constructor);
        return new RsCall(new RsName($"{name}::{(@struct.Constructors.Count == 1 ? "new" : $"new_{index}")}"), Arguments(constructor, created.ArgumentsList.arguments));
    }

    private RsExpr Call(IrCall call)
    {
        if (Target(call) is not { } found || !owner.Knows(found.Function))
            throw new Unsupported("Only the calls to the functions of the module can be written for Rust yet", call.Location);

        var (target, receiver, isImplicit) = found;
        var arguments = Arguments(target, call.ArgumentsList.arguments);

        // A function of a namespace.
        if (target.Owner is not TqStruct @struct) return new RsCall(new RsName(owner.NameOf(target)), arguments);

        var name = owner.MethodName(target);
        if (target.IsStatic) return new RsCall(new RsName($"{owner.NameOf(@struct)}::{name}"), arguments);
        return new RsMethodCall(isImplicit ? new RsName(_receiver) : Value(receiver!), name, arguments);
    }
}
