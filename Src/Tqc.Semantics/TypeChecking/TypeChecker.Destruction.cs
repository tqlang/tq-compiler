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
            OnlyOnSuccess = requireValue;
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
        public bool OnlyOnSuccess { get; }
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
            Body(function.Body!, isLoop: false);
        }

        private readonly HashSet<IrBody> _catches = new(ReferenceEqualityComparer.Instance);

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
                var cleanup = Destroys(_scopes.SelectMany(scope => scope.Variables).Where(owned => !owned.OnlyOnSuccess).ToList(), errorExit: true).ToArray();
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

            for (var index = 0; index < body.Children.Count; index++) body.Children[index] = Statement(body.Children[index]);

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
            if (scope.Variables.Count == 0 && !isLoop) return rewritten;

            var block = new IrBody(statement.Location);
            block.Children.Add(rewritten);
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
                    var alive = _scopes.SelectMany(scope => scope.Variables).Where(owned => (returned == null || !owned.Key.Equals(returned)) && !(returnStatement.Throws && owned.OnlyOnSuccess)).ToList();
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
                    return new IrDestroy(call.Location, call);

                case IrExpressionStatement statement:
                    return statement with { Expression = (IrExpression)Node(statement.Expression) };

                case IrLocal local:
                    Declare(local);
                    Undefined(local);

                    // It has no value yet, so it is only destroyed if one was assigned: the backend keeps a flag, as for `destroy`.
                    if (LifetimeChecker.VariableKey(local) is { } unassigned && IsOwned(unassigned))
                        _function.DeletedVariables.Add(unassigned);
                    return local;

                // What a variable is made from a place that exists is a copy, which does not destroy: the variable that has the value does.
                case IrAssign { Target: IrLocal local } assign:
                    if (!IsPlace(assign.Source)) Declare(local);
                    return assign;

                case IrAssign assign when LifetimeChecker.VariableKey(assign.Target) is { } key && IsOwned(key):
                    return assign with { DestroyOld = true };

                case IrMatch match:
                    return match with
                    {
                        Arms = match.Arms.Select(arm => arm.Body is IrBody body ? arm with { Body = Branch(body, false) } : arm).ToArray(),
                    };

                default:
                    return node;
            }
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
        }

        private bool IsOwned(object key) => _scopes.Any(scope => scope.Variables.Any(owned => owned.Key.Equals(key)));
    }
}
