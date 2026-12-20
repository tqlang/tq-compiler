using Tqc.Core;
using Tqc.IR;
using Tqc.IR.Nodes;
using Tqc.IR.ProgramMembers.Primitive;
using Tqc.IR.ProgramMembers.Tq;
using Tqc.IR.References;

namespace Tqc.Semantics;

/// <summary>
/// Where a variable that has a destructor stops being accessible, the destructor is called: at the end of its block, before a `return` or a
/// `break` that leaves it, and when a new value replaces the one it has. The type checker adds the <see cref="IrDestroy"/> there, once the
/// function is checked; a variable that `destroy` already destroyed is skipped when the code runs (the backend keeps a flag for those).
/// Only the variable that has the value destroys it: a copy does not. A parameter is not destroyed by the function (the value is the
/// caller's), nor is a variable that is made from a place that exists (`let b = a`, `let b = list[i]`, `let b = a.field`), and a variable that
/// is returned (`return result`) is the value of the call, which the one who receives it has.
/// </summary>
internal sealed partial class TypeChecker
{
    private TypeTable TypeTable => types;

    /// <summary>What runs where a block is left: the destruction of a variable of the block, or a `defer` of it.</summary>
    private sealed class Owned
    {
        public Owned(object key, IrExpression variable)
        {
            Key = key;
            Variable = variable;
            Action = new IrDestroy(variable.Location, variable);
        }

        /// <summary>The check that a variable declared with `∅` got a value.</summary>
        public Owned(object key, IrExpression variable, bool requireValue)
        {
            Key = (key, "require");
            Variable = variable;
            Action = new IrDestroy(variable.Location, variable) { RequireValue = true };
        }

        public Owned(IrDefer defer)
        {
            Key = defer;
            Variable = null;
            Action = defer;
            OnlyOnError = defer.OnlyOnError;
        }

        public object Key { get; }
        public IrExpression? Variable { get; }

        /// <summary>
        /// The same statement wherever it runs: the backend makes one block of finalization of the function out of those that are the same (a
        /// `return` goes to the block of the innermost action, which goes on to the ones around it).
        /// </summary>
        public IrStatement Action { get; }

        /// <summary>An `errdefer`: it does not run where the block is left in any way that is not an error.</summary>
        public bool OnlyOnError { get; }

        /// <summary>It does not run where the function returns an error: a variable that has no value then is no mistake.</summary>
    }

    private sealed class DestructionScope(bool isLoop, bool isCatch = false)
    {
        public bool IsLoop { get; } = isLoop;
        public bool IsCatch { get; } = isCatch;
        public List<Owned> Variables { get; } = [];
    }

    private sealed class Destruction(TypeChecker checker)
    {
        private readonly List<DestructionScope> _scopes = [];

        private TqFunction _function = null!;

        public void Function(TqFunction function)
        {
            _function = function;

            // A parameter that is consumed is the function's: it destroys it where the body ends, unless it was moved or returned.
            var consumed = new List<Owned>();
            foreach (var parameter in function.Parameters ?? [])
            {
                if (!parameter.Consume || TypeExpressions.Raw(parameter.Type) is not { } type || !Destructors.IsByValue(type) || !Destructors.Has(type)) continue;

                var reference = new IrReference(function.Body!.Location, new ParameterReference(parameter));
                checker.TypeTable.Set(reference, type);
                consumed.Add(new Owned(parameter, reference));
            }

            Body(function.Body!, isLoop: false, consumed);
        }

        private readonly HashSet<IrBody> _catches = new(ReferenceEqualityComparer.Instance);

        /// <summary>The temporaries of the statement that is done: what makes them goes before it, and their destruction goes after it.</summary>
        private readonly List<IrNode> _before = [];
        private readonly List<IrNode> _after = [];
        private int _temporaries;

        /// <summary>A statement of a block: the blocks of the `catch`es of its expressions are done where it is.</summary>
        private IrNode Statement(IrNode node)
        {
            if (node is not IrBody) Catches(node);
            return Node(node);
        }

        private void Catches(IrNode node)
        {
            foreach (var child in ExpressionsOf(node)) Catches(child);

            // `try` returns the error from the function: what is alive there is destroyed on the way out, as in a `return`.
            if (node is IrUnary { Operator: UnaryOperator.Try } tried)
            {
                var cleanup = Destroys(_scopes.SelectMany(scope => scope.Variables).ToList(), errorExit: true).ToArray();
                tried.Cleanup = cleanup.Length == 0 ? null : cleanup;
            }

            // After its operand; the same block is in each version of an expression that depends on the sizes of the target.
            if (node is IrCatch caught && _catches.Add(caught.Body)) Body(caught.Body, isLoop: false, isCatch: true);
        }

        private void Body(IrBody body, bool isLoop, IEnumerable<Owned>? first = null, bool isCatch = false)
        {
            var scope = new DestructionScope(isLoop, isCatch);
            if (first != null) scope.Variables.AddRange(first);
            _scopes.Add(scope);

            var children = new List<IrNode>();
            foreach (var child in body.Children)
            {
                var done = Statement(child);
                children.AddRange(_before);
                children.Add(done);
                children.AddRange(_after);
                _before.Clear();
                _after.Clear();
            }

            body.Children.Clear();
            body.Children.AddRange(children);

            _scopes.RemoveAt(_scopes.Count - 1);
            if (body.Children.Count == 0 || body.Children[^1] is not (IrReturnStatement or IrBreak or IrContinue))
                body.Children.AddRange(Destroys(scope.Variables));
        }

        /// <summary>
        /// What runs when the variables and the defers are left, the last one first. `errorExit`: the exit is an error of the function, where
        /// the `errdefer` run too.
        /// </summary>
        private static IEnumerable<IrStatement> Destroys(IEnumerable<Owned> variables, bool errorExit = false) =>
            variables.Reverse().Where(owned => errorExit || !owned.OnlyOnError).Select(owned => owned.Action);

        /// <summary>A statement that is not a block: a scope of its own, as the block it would be.</summary>
        private IrStatement Branch(IrStatement statement, bool isLoop)
        {
            if (statement is IrBody body)
            {
                Body(body, isLoop);
                return body;
            }

            var scope = new DestructionScope(isLoop);
            _scopes.Add(scope);
            var rewritten = (IrStatement)Statement(statement);
            _scopes.RemoveAt(_scopes.Count - 1);
            var before = _before.ToArray();
            var after = _after.ToArray();
            _before.Clear();
            _after.Clear();
            if (scope.Variables.Count == 0 && !isLoop && before.Length == 0 && after.Length == 0) return rewritten;

            var block = new IrBody(statement.Location);
            block.Children.AddRange(before);
            block.Children.Add(rewritten);
            block.Children.AddRange(after);
            if (rewritten is not (IrReturnStatement or IrBreak or IrContinue)) block.Children.AddRange(Destroys(scope.Variables));
            return block;
        }

        private IrNode Node(IrNode node)
        {
            switch (node)
            {
                case IrBody body:
                    Body(body, isLoop: false);
                    return body;

                // Where it is written it does nothing: it runs where the block is left.
                case IrDefer defer:
                {
                    var body = Branch(defer.Body, isLoop: false);
                    _scopes[^1].Variables.Add(new Owned(defer with { Body = body }));
                    return new IrBody(defer.Location);
                }

                case IrIf ifStatement:
                    return ifStatement with
                    {
                        Then = Branch(ifStatement.Then, false),
                        Else = ifStatement.Else == null ? null : Branch(ifStatement.Else, false),
                    };

                case IrWhile loop:
                    return loop with { Body = Branch(loop.Body, true) };

                // The variables of a `for` do not own their values, so nothing destroys them.
                case IrFor loop:
                    return loop with { Body = Branch(loop.Body, true) };

                case IrReturnStatement returnStatement:
                {
                    // A variable that is returned goes to the one who called: it is not destroyed here.
                    var returned = returnStatement.ReturnValue != null ? LifetimeChecker.VariableKey(returnStatement.ReturnValue) : null;
                    var alive = _scopes.SelectMany(scope => scope.Variables).Where(owned => (returned == null || !owned.Key.Equals(returned))).ToList();
                    var cleanup = Destroys(alive, errorExit: true).ToArray();
                    return cleanup.Length == 0 ? returnStatement : returnStatement with { Cleanup = cleanup };
                }

                case IrBreak @break:
                {
                    // The scopes the loop (or, with a value, the `catch`) leaves: the ones inside it, down to its own.
                    var leaving = new List<Owned>();
                    for (var index = _scopes.Count - 1; index >= 0; index--)
                    {
                        leaving.InsertRange(0, _scopes[index].Variables);
                        if (@break.Value != null ? _scopes[index].IsCatch : _scopes[index].IsLoop) break;
                    }

                    var cleanup = Destroys(leaving).ToArray();
                    return cleanup.Length == 0 ? @break : @break with { Cleanup = cleanup };
                }

                case IrContinue @continue:
                {
                    // The scopes of the turn: the ones inside the loop, down to its own.
                    var leaving = new List<Owned>();
                    for (var index = _scopes.Count - 1; index >= 0; index--)
                    {
                        leaving.InsertRange(0, _scopes[index].Variables);
                        if (_scopes[index].IsLoop) break;
                    }

                    var cleanup = Destroys(leaving).ToArray();
                    return cleanup.Length == 0 ? @continue : @continue with { Cleanup = cleanup };
                }

                case IrSizeChoiceStatement choice:
                    return choice with
                    {
                        Variants = choice.Variants.Select(variant => variant with { Statement = (IrStatement)Statement(variant.Statement) }).ToArray(),
                    };

                // The value of a call that nobody keeps is destroyed at once.
                case IrExpressionStatement { Expression: var call and (IrCall or IrCatch) }
                    when checker.TypeTable.Get(call) is { } resultType && Destructors.IsByValue(resultType) && Destructors.Has(resultType):
                    return new IrDestroy(call.Location, Hoist(call));

                case IrExpressionStatement statement:
                {
                    var made = Node(statement.Expression);
                    if (made is not IrExpression expression) return made;
                    var hoisted = Temporaries(expression);
                    return hoisted == statement.Expression ? statement with { Expression = expression } : statement with { Expression = hoisted };
                }

                case IrLocal local:
                    Declare(local);
                    Undefined(local);

                    // It has no value yet, so it is only destroyed if one was assigned: the backend keeps a flag, as for `destroy`.
                    if (LifetimeChecker.VariableKey(local) is { } unassigned && IsOwned(unassigned))
                        _function.DeletedVariables.Add(unassigned);
                    return local;

                // What a variable is made from a place that exists is a copy, which does not destroy: the variable that has the value does.
                case IrAssign { Target: IrLocal local } assign:
                {
                    if (!IsPlace(assign.Source)) Declare(local);
                    return Temporaries(assign);
                }

                // A variable that gets what it already has: it is its own alias, so nothing happens.
                case IrAssign assign when IsSamePlace(assign.Target, assign.Source):
                    return new IrBody(assign.Location);

                // An element that has a value is destroyed before the new one takes its place.
                case IrAssign { Target: IrIndex { Target: IrReference { Reference: LocalReference array }, Indices.Length: 1 } } assign
                    when LifetimeChecker.VariableKey(array.Local) is { } arrayKey && _destructibleArrays.Contains(arrayKey):
                    return assign with { DestroyOld = true };

                case IrAssign assign when LifetimeChecker.VariableKey(assign.Target) is { } key && IsOwned(key):
                    return Temporaries(assign with { DestroyOld = true });

                case IrAssign assign:
                    return Temporaries(assign);

                case IrMatch match:
                    return match with
                    {
                        Arms = match.Arms.Select(arm => arm.Body is IrBody body ? arm with { Body = Branch(body, false) } : arm).ToArray(),
                    };

                default:
                    return node;
            }
        }

        private static bool IsSamePlace(IrExpression first, IrExpression second) => (first, second) switch
        {
            (IrReference { Reference: LocalReference or ParameterReference } a, IrReference { Reference: LocalReference or ParameterReference } b) =>
                LifetimeChecker.VariableKey(a) is { } key && key.Equals(LifetimeChecker.VariableKey(b)),
            (IrAccess { access.Reference: FieldReference { Field: var a } } left, IrAccess { access.Reference: FieldReference { Field: var b } } right) =>
                ReferenceEquals(a, b) && IsSamePlace(left.baseExpr, right.baseExpr),
            _ => false,
        };

        /// <summary>
        /// The value that a call or a `new` makes, where nobody keeps it (an argument passed by value, what a field or a function is taken from),
        /// is a local that this statement makes: it is destroyed right after the statement.
        /// </summary>
        private IrExpression Temporaries(IrExpression expression)
        {
            var hoisted = Hoist(expression);
            return hoisted;
        }

        private IrExpression Hoist(IrExpression expression)
        {
            switch (expression)
            {
                case IrCall call:
                {
                    var callee = Hoist(call.callee);
                    HoistArguments(call.ArgumentsList, CopyChecker.ParametersOf(call));
                    return callee == call.callee ? call : Keep(call, call with { callee = callee });
                }

                case IrNew @new:
                    HoistArguments(@new.ArgumentsList, (@new.Constructor as TqFunction)?.Parameters);
                    return @new;

                case IrAccess access:
                {
                    var @base = Temporary(Hoist(access.baseExpr));
                    return @base == access.baseExpr ? access : Keep(access, access with { baseExpr = @base });
                }

                case IrConvert convert:
                {
                    var inner = Hoist(convert.Expression);
                    return inner == convert.Expression ? convert : Keep(convert, convert with { Expression = inner });
                }

                case IrAssign assign:
                {
                    var source = Hoist(assign.Source);
                    return source == assign.Source ? assign : Keep(assign, assign with { Source = source });
                }

                case IrBinary binary:
                {
                    var left = Hoist(binary.Left);
                    var right = Hoist(binary.Right);
                    return left == binary.Left && right == binary.Right ? binary : Keep(binary, binary with { Left = left, Right = right });
                }

                default:
                    return expression;
            }
        }

        /// <summary>The value that is given to a parameter that is consumed is the function's to destroy, not a temporary of this statement.</summary>
        private void HoistArguments(IrArgumentsList list, TqParameter[]? parameters)
        {
            for (var index = 0; index < list.arguments.Length; index++)
            {
                var hoisted = Hoist(list.arguments[index]);
                var consumed = index < (parameters?.Length ?? 0) && parameters![index].Consume;
                list.arguments[index] = consumed ? hoisted : Temporary(hoisted);
            }
        }

        private IrExpression Keep(IrExpression old, IrExpression made)
        {
            if (checker.TypeTable.Get(old) is { } type) checker.TypeTable.Set(made, type);
            return made;
        }

        /// <summary>A call or a `new` that has a destructor becomes a local of this statement; any other expression is as it is.</summary>
        private IrExpression Temporary(IrExpression expression)
        {
            if (expression is not (IrCall or IrNew { Allocator: null })
                || checker.TypeTable.Get(expression) is not { } type || !Destructors.IsByValue(type) || !Destructors.Has(type))
                return expression;

            var local = new IrLocal(expression.Location, null, $"__temporary{++_temporaries}");
            checker.TypeTable.Set(local, type);
            var declaration = new IrAssign(expression.Location, local, expression);
            checker.TypeTable.Set(declaration, type);
            _before.Add(declaration);

            var reference = new IrReference(expression.Location, new LocalReference(local));
            checker.TypeTable.Set(reference, type);
            var destroyed = new IrReference(expression.Location, new LocalReference(local));
            checker.TypeTable.Set(destroyed, type);
            _after.Insert(0, new IrDestroy(expression.Location, destroyed));
            return reference;
        }

        private static bool IsPlace(IrExpression expression) => expression switch
    {
        IrReference { Reference: LocalReference or ParameterReference or FieldReference } => true,
        IrAccess or IrIndex => true,
        IrConvert convert => IsPlace(convert.Expression),
        _ => false,
    };

    private void Declare(IrLocal local)
        {
            if (checker.TypeTable.Get(local) is not { } type || !Destructors.Has(type)) return;

            var reference = new IrReference(local.Location, new LocalReference(local));
            checker.TypeTable.Set(reference, type);
            _scopes[^1].Variables.Add(new Owned(LifetimeChecker.VariableKey(local)!, reference));
        }

        /// <summary>A variable declared with `∅` that has no value at some way out of the function is checked where it goes out of scope.</summary>
        private void Undefined(IrLocal local)
        {
            if (!local.IsUndefined || LifetimeChecker.VariableKey(local) is not { } key || !_function.UndefinedAtExit.Contains(key)) return;

            var reference = new IrReference(local.Location, new LocalReference(local));
            if (checker.TypeTable.Get(local) is { } type) checker.TypeTable.Set(reference, type);
            _scopes[^1].Variables.Add(new Owned(key, reference, requireValue: true));

            // The elements that have a destructor are destroyed where the array goes out of scope: those that have a value.
            if (local.type != null && TypeExpressions.Raw(local.type) is ArrayTypeRef { Element: var element } && Destructors.Has(element))
            {
                _destructibleArrays.Add(key);
                _scopes[^1].Variables.Add(new Owned((key, "elements"), reference));
            }
        }

        /// <summary>The arrays declared with `∅` whose elements have a destructor.</summary>
        private readonly HashSet<object> _destructibleArrays = [];

        private bool IsOwned(object key) => _scopes.Any(scope => scope.Variables.Any(owned => owned.Key.Equals(key)));
    }
}
