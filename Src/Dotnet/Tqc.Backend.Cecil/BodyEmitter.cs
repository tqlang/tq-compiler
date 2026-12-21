using System.Numerics;
using System.Text;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Tqc.Core;
using Tqc.Dotnet.ProgramMembers;
using Tqc.IR;
using Tqc.IR.Nodes;
using Tqc.IR.Targets;
using Tqc.IR.ProgramMembers;
using Tqc.IR.ProgramMembers.Primitive;
using Tqc.IR.ProgramMembers.Tq;
using Tqc.IR.References;
using CecilField = Mono.Cecil.FieldReference;
using IrField = Tqc.IR.References.FieldReference;
using ParameterReference = Tqc.IR.References.ParameterReference;

namespace Tqc.Backend.Cecil;

/// <summary>
/// The code of one function. The IR is already typed (<see cref="TypeTable"/>) and every name is bound, so each node
/// is a short sequence of instructions; the type of a node says what is on the stack after it.
///
/// A literal has no type of its own: it takes the one that is expected where it is used. An operand is converted to
/// the type of the operation. `a + b` is checked (it throws on overflow); `+%`, `-%` and `*%` wrap.
/// </summary>
internal sealed partial class BodyEmitter
{
    private readonly ModuleEmitter _owner;
    private readonly TqFunction _function;
    private MethodDefinition _method;
    private ILProcessor _il;
    private ModuleDefinition _target; // where the instructions go: the module, or `Tq.Runtime` while a helper is made
    private readonly TypeTable _types;

    private readonly Dictionary<IrLocal, VariableDefinition> _locals = [];

    // A variable that is a struct of a hierarchy and whose reference is taken (`&x`) lives in a `Box` (see ModuleEmitter.Hierarchy): `&x` is
    // that same object, so what is written through the reference is what the variable has. The value of the variable is `box.Value`.
    private readonly Dictionary<IrLocal, VariableDefinition> _boxedLocals = [];

    /// <summary>The address that a chain of `[TqReturnsSelf]` calls is made on, kept while the chain is emitted (see `SelfChainRoot`).</summary>
    private readonly Dictionary<IrExpression, VariableDefinition> _pinnedAddresses = new(ReferenceEqualityComparer.Instance);

    /// <summary>The variables whose reference is taken: only they live in a `Box`. The others are locals of the method.</summary>
    private HashSet<IrLocal>? _referenced;
    private readonly Stack<Instruction> _breakTargets = new();

    /// <summary>Where a `continue` of each loop goes: the end of its body, where the step and the next turn are.</summary>
    private readonly Stack<Instruction> _continueTargets = new();

    /// <summary>
    /// Where each path that leaves from the middle of an expression begins (a `try`, or a `return` and the `break` of a loop inside a
    /// `catch`), with the mark of the place it goes to, whose values stay on the stack; none for what returns.
    /// </summary>
    private readonly List<(Instruction Start, Instruction? Base)> _earlyLeaves = [];

    /// <summary>For the end of each loop, a mark where the loop is, which has the stack the loop has.</summary>
    private readonly Dictionary<Instruction, Instruction> _loopMarks = [];

    /// <summary>The `catch`es around the code being emitted: where their value goes, and what is around them.</summary>
    private readonly Stack<CatchTarget> _catches = new();

    private sealed record CatchTarget(Instruction Done, VariableDefinition? Result, int Loops, int Protected);

    /// <summary>A `break` of this loop is about to be emitted from here; a `continue` goes to `next`.</summary>
    private void PushLoop(Instruction end, Instruction next)
    {
        _continueTargets.Push(next);
        var mark = _il.Create(OpCodes.Nop);
        _il.Append(mark);
        _loopMarks[end] = mark;
        _breakTargets.Push(end);
    }

    /// <summary>What comes next leaves the values that are on the stack (see DiscardBeforeEarlyLeaves).</summary>
    private void MarkEarlyLeave(Instruction? to = null)
    {
        var start = _il.Create(OpCodes.Nop);
        _il.Append(start);
        _earlyLeaves.Add((start, to));
    }

    public BodyEmitter(ModuleEmitter owner, TqFunction function, MethodDefinition method, ILProcessor il)
    {
        _owner    = owner;
        _function = function;
        _method   = method;
        _il       = il;
        _target   = owner.Module;
        _types    = owner.Tq.Types;
    }

    /// <summary>
    /// Whether a variable that a `destroy` destroys is alive (see `TqFunction.DeletedVariables`): set when it gets a value, cleared by `destroy`,
    /// read where the variable is destroyed because it goes out of scope. The variables nothing deletes are always alive and have none.
    /// </summary>
    private readonly Dictionary<object, VariableDefinition> _aliveFlags = [];

    private VariableDefinition? AliveFlag(IrNode? variable) =>
        variable != null && IrVariables.KeyOf(variable) is { } key && _aliveFlags.TryGetValue(key, out var flag) ? flag : null;

    private void SetAlive(IrNode? variable, bool alive)
    {
        SetInitialized(variable, alive);
        if (AliveFlag(variable) is not { } flag) return;
        _il.Emit(alive ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
        _il.Emit(OpCodes.Stloc, flag);
    }

    /// <summary>
    /// The variables declared with `∅` that may have no value at a way out of the function (`TqFunction.UndefinedAtExit`) have a bit in a
    /// mask: set when they are assigned, read where they go out of scope (`IrDestroy.RequireValue`). A mask is a `ulong`: 64 variables.
    /// </summary>
    private readonly Dictionary<object, (VariableDefinition Mask, int Bit)> _initializedBits = [];
    private readonly List<VariableDefinition> _initializedMasks = [];

    /// <summary>The elements of the arrays declared with `∅`: a `ulong[]` with one bit for each, set when the element is assigned.</summary>
    private readonly Dictionary<object, (VariableDefinition Bits, int Length)> _elementBits = [];
    private VariableDefinition? _elementIndex;

    private void DeclareElementBits(IrLocal local)
    {
        if (!local.IsUndefined || IrVariables.KeyOf(local) is not { } key || !_function.UndefinedAtExit.Contains(key)) return;
        if (local.type == null || TypeExpressions.Raw(local.type) is not ArrayTypeRef { Length: var length }) return;

        if (!_elementBits.TryGetValue(key, out var slot))
        {
            slot = (NewVariable(new ArrayType(Core("System.UInt64"))), length);
            _elementBits[key] = slot;
        }

        // Declared again (in a loop): no element has a value yet.
        _il.Emit(OpCodes.Ldc_I4, (length + 63) / 64);
        _il.Emit(OpCodes.Newarr, Core("System.UInt64"));
        _il.Emit(OpCodes.Stloc, slot.Bits);
    }

    /// <summary>Right after the index of an element that is going to be assigned is on the stack: keeps it to set the bit of the element.</summary>
    private void KeepElementIndex(IrIndex index)
    {
        if (IrVariables.KeyOf(index.Target) is not { } key || !_elementBits.ContainsKey(key)) return;
        _elementIndex ??= NewVariable(Core("System.Int32"));
        _il.Emit(OpCodes.Dup);
        _il.Emit(OpCodes.Stloc, _elementIndex);
    }

    private void SetElementInitialized(IrIndex index)
    {
        if (_elementIndex == null || IrVariables.KeyOf(index.Target) is not { } key || !_elementBits.TryGetValue(key, out var slot)) return;

        // bits[i >> 6] |= 1UL << (i & 63)
        _il.Emit(OpCodes.Ldloc, slot.Bits);
        _il.Emit(OpCodes.Ldloc, _elementIndex);
        _il.Emit(OpCodes.Ldc_I4_6);
        _il.Emit(OpCodes.Shr);
        _il.Emit(OpCodes.Ldelema, Core("System.UInt64"));
        _il.Emit(OpCodes.Dup);
        _il.Emit(OpCodes.Ldind_I8);
        _il.Emit(OpCodes.Ldc_I8, 1L);
        _il.Emit(OpCodes.Ldloc, _elementIndex);
        _il.Emit(OpCodes.Ldc_I4, 63);
        _il.Emit(OpCodes.And);
        _il.Emit(OpCodes.Shl);
        _il.Emit(OpCodes.Or);
        _il.Emit(OpCodes.Stind_I8);
    }

    private void DeclareInitializedBit(IrLocal local)
    {
        DeclareElementBits(local);
        if (!local.IsUndefined || IrVariables.KeyOf(local) is not { } key || !_function.UndefinedAtExit.Contains(key)) return;

        if (!_initializedBits.TryGetValue(key, out var slot))
        {
            var index = _initializedBits.Count;
            if (index / 64 >= _initializedMasks.Count)
            {
                var mask = NewVariable(Core("System.UInt64"));
                _il.Emit(OpCodes.Ldc_I8, 0L);
                _il.Emit(OpCodes.Stloc, mask);
                _initializedMasks.Add(mask);
            }

            slot = (_initializedMasks[index / 64], index % 64);
            _initializedBits[key] = slot;
        }

        // Declared again (in a loop): no value yet.
        SetInitialized(local, false);
    }

    private void SetInitialized(IrNode? variable, bool initialized)
    {
        if (initialized && variable is IrIndex { Indices.Length: 1 } element)
        {
            SetElementInitialized(element);
            return;
        }

        if (variable == null || IrVariables.KeyOf(variable) is not { } key || !_initializedBits.TryGetValue(key, out var slot)) return;

        _il.Emit(OpCodes.Ldloc, slot.Mask);
        if (initialized)
        {
            _il.Emit(OpCodes.Ldc_I8, 1L << slot.Bit);
            _il.Emit(OpCodes.Or);
        }
        else
        {
            _il.Emit(OpCodes.Ldc_I8, ~(1L << slot.Bit));
            _il.Emit(OpCodes.And);
        }

        _il.Emit(OpCodes.Stloc, slot.Mask);
    }

    /// <summary>Where an array declared with `∅` goes out of scope: every element must have got a value.</summary>
    private void EmitRequireElements(IrDestroy destroy, VariableDefinition bits, int length)
    {
        var name = destroy.Variable is IrReference { Reference: LocalReference named } ? named.Local.name : "an array";
        var position = NewVariable(Core("System.Int32"));
        var loop = _il.Create(OpCodes.Nop);
        var next = _il.Create(OpCodes.Nop);
        var fail = _il.Create(OpCodes.Nop);
        var done = _il.Create(OpCodes.Nop);

        _il.Emit(OpCodes.Ldc_I4_0);
        _il.Emit(OpCodes.Stloc, position);
        _il.Append(loop);
        _il.Emit(OpCodes.Ldloc, position);
        _il.Emit(OpCodes.Ldc_I4, length);
        _il.Emit(OpCodes.Bge, done);

        // (bits[i >> 6] >> (i & 63)) & 1
        _il.Emit(OpCodes.Ldloc, bits);
        _il.Emit(OpCodes.Ldloc, position);
        _il.Emit(OpCodes.Ldc_I4_6);
        _il.Emit(OpCodes.Shr);
        _il.Emit(OpCodes.Ldelem_I8);
        _il.Emit(OpCodes.Ldloc, position);
        _il.Emit(OpCodes.Ldc_I4, 63);
        _il.Emit(OpCodes.And);
        _il.Emit(OpCodes.Shr_Un);
        _il.Emit(OpCodes.Ldc_I8, 1L);
        _il.Emit(OpCodes.And);
        _il.Emit(OpCodes.Brfalse, fail);
        _il.Emit(OpCodes.Br, next);

        _il.Append(fail);
        _il.Emit(OpCodes.Ldstr, $"Element of '{name}' was declared with ∅ and has no value where it goes out of scope (in '{_function.Name}')");
        _il.Emit(OpCodes.Newobj, _owner.ExceptionConstructor("System.InvalidOperationException"));
        _il.Emit(OpCodes.Throw);

        _il.Append(next);
        _il.Emit(OpCodes.Ldloc, position);
        _il.Emit(OpCodes.Ldc_I4_1);
        _il.Emit(OpCodes.Add);
        _il.Emit(OpCodes.Stloc, position);
        _il.Emit(OpCodes.Br, loop);
        _il.Append(done);
    }

    /// <summary>Where a variable declared with `∅` goes out of scope: if its bit is not set, it never got a value.</summary>
    private void EmitRequireValue(IrDestroy destroy)
    {
        if (IrVariables.KeyOf(destroy.Variable) is { } arrayKey && _elementBits.TryGetValue(arrayKey, out var elements))
        {
            EmitRequireElements(destroy, elements.Bits, elements.Length);
            return;
        }

        if (IrVariables.KeyOf(destroy.Variable) is not { } key || !_initializedBits.TryGetValue(key, out var slot)) return;

        var name = destroy.Variable is IrReference { Reference: LocalReference named } ? named.Local.name : "a variable";
        var ok = _il.Create(OpCodes.Nop);
        _il.Emit(OpCodes.Ldloc, slot.Mask);
        _il.Emit(OpCodes.Ldc_I8, 1L << slot.Bit);
        _il.Emit(OpCodes.And);
        _il.Emit(OpCodes.Brtrue, ok);
        _il.Emit(OpCodes.Ldstr, $"'{name}' was declared with ∅ and has no value where it goes out of scope (in '{_function.Name}')");
        _il.Emit(OpCodes.Newobj, _owner.ExceptionConstructor("System.InvalidOperationException"));
        _il.Emit(OpCodes.Throw);
        _il.Append(ok);
    }

    public void Emit()
    {
        foreach (var key in _function.DeletedVariables)
        {
            var flag = NewVariable(Core("System.Boolean"));
            _aliveFlags[key] = flag;

            // A parameter has its value from the start.
            if (key is TqParameter)
            {
                _il.Emit(OpCodes.Ldc_I4_1);
                _il.Emit(OpCodes.Stloc, flag);
            }
        }

        // A class starts by calling the constructor of what it extends.
        if (_function is TqConstructor && _function.Owner is TqStruct structure && ModuleEmitter.IsClass(structure)
            && _owner.FindBaseConstructor(structure) is { } baseConstructor)
        {
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Call, baseConstructor);
        }

        // A struct by value that extends another one starts its `__base` with the constructor of that one, if it has one.
        else if (_function is TqConstructor && _function.Owner is TqStruct derived
                 && _owner.Backend.BaseFields.TryGetValue(_method.DeclaringType.FullName, out var baseField)
                 && _owner.FindBaseConstructor(derived) is { } valueBaseConstructor)
        {
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Ldflda, _owner.Use(baseField));
            _il.Emit(OpCodes.Call, valueBaseConstructor);
        }

        if (_function is TqConstructor) EmitInitializers();
        if (_function.Body != null) EmitStatement(_function.Body);

        // What a destructor does after its own body: destroys the fields and what the struct extends.
        if (_function is TqDestructor && _function.Owner is TqStruct destroyed)
            _owner.EmitDestructorTail(_il, destroyed, _method.DeclaringType);

        // The end of the function: what a function without `return` at its end gives (nothing, where the last thing it does is leave).
        var returnType = ReturnType;
        if (EndsInLeave()) { }
        else if (IsVoid(returnType))
            _il.Emit(OpCodes.Ret);
        else if (IsFailable(returnType, out var result) && IsVoid(result))
            EmitDefaultReturn();
        else
            _owner.EmitStub(_il, $"Tq: '{_function.Name}' reached its end without returning a value");

        EmitFinalization();

        if (_exit != null)
        {
            _il.Append(_exit);
            if (_exitValue != null) _il.Emit(OpCodes.Ldloc, _exitValue);
            EmitReturnValue();
        }

        DiscardBeforeEarlyLeaves();
        ImportBody();
        CheckProtectedBlocks();
        EmitStackBlocks();
        FinishDebugInformation();
    }

    /// <summary>
    /// Whether the code already ends with `ret` or `throw`, so what a function without `return` at its end gives would be
    /// code that never runs. A mark (`nop`) that no jump goes to is not code after it, and is taken away.
    /// </summary>
    private bool EndsInLeave()
    {
        var code = _il.Body.Instructions;

        while (code.Count > 1 && code[^1].OpCode == OpCodes.Nop && !IsJumpTarget(code[^1]) && !_marks.Any(mark => mark.Anchor == code[^1]))
            _il.Remove(code[^1]);

        return code.Count > 0 && code[^1].OpCode.Code is Code.Ret or Code.Throw;
    }

    private bool IsJumpTarget(Instruction instruction) =>
        _il.Body.Instructions.Any(other => ReferenceEquals(other.Operand, instruction) || other.Operand is Instruction[] targets && targets.Contains(instruction))
        // The start and the end of a protected block are also places that something refers to.
        || _il.Body.ExceptionHandlers.Any(handler => handler.TryStart == instruction || handler.TryEnd == instruction
            || handler.HandlerStart == instruction || handler.HandlerEnd == instruction);

    // ---- Helpers

    private void Report(string message, SourceLocation? location) => _owner.Report(message, location);
    private TypeReference Core(string name) => _owner.Backend.Core.Require(_target, name);

    /// <summary>
    /// The version of a decision on the sizes that is for this target: the one whose sizes are the ones the target has (see `CecilBackend.Abi`).
    /// A size the target has more than one candidate for (`iptr` of .NET) matches nothing: the backend does not choose it while compiling yet.
    /// </summary>
    private T? ChooseBySize<T>(IEnumerable<T> variants, Func<T, TargetSizes> sizesOf, SourceLocation location) where T : class
    {
        var chosen = variants.FirstOrDefault(variant => sizesOf(variant).Matches(CecilBackend.Abi));
        if (chosen == null) Report("No version of this code is for the sizes of this target: it depends on the size of a type that has more than one in it", location);
        return chosen;
    }

    /// <summary>
    /// IL cannot instantiate a generic with a reference (`*T`) or with void (`opaque`): they are given what is as large, a native
    /// integer and a byte.
    /// </summary>
    private TypeReference MethodTypeArgument(TypeReference type) =>
        type is ByReferenceType ? _owner.Module.TypeSystem.IntPtr : IsVoid(type) ? _owner.Module.TypeSystem.Byte : type;

    private static bool IsVoid(TypeReference? type) => type == null || type.FullName == "System.Void";

    /// <summary>`Tq.Failable` (`!void`) and `Tq.Failable&lt;T&gt;` (`!T`); `result` is `T`, or void.</summary>
    private bool IsFailable(TypeReference type, out TypeReference result)
    {
        result = Core("System.Void");

        if (type.FullName == _owner.Backend.Runtime.FailableName) return true;
        if (type is GenericInstanceType generic && generic.ElementType.FullName == _owner.Backend.Runtime.FailableOfName)
        {
            result = generic.GenericArguments[0];
            return true;
        }

        return false;
    }

    /// <summary>The initial values of the fields of the struct, which a constructor gives before its own code.</summary>
    internal void EmitInitializers()
    {
        if (_function.Owner is not TqStruct structure) return;

        foreach (var (field, definition) in _owner.InstanceInitializers(structure))
        {
            _il.Emit(OpCodes.Ldarg_0);
            if (definition.DeclaringType.IsValueType) EmitBasePath(_method.DeclaringType, definition.DeclaringType);

            var host = TqHost(null, definition.DeclaringType);
            var fieldType = host != null ? Instantiate(definition.FieldType, [], host.GenericArguments) : definition.FieldType;
            if (field.Value != null) EmitValue(field.Value, fieldType);
            else EmitNewArray(field, fieldType);
            _il.Emit(OpCodes.Stfld, host != null ? OnHost(_owner.Use(definition), host) : _owner.Use(definition));
        }
    }

    /// <summary>The memory of an array field that was declared without a value: all of its elements, zeroed.</summary>
    private void EmitNewArray(TqField field, TypeReference fieldType)
    {
        if (fieldType is not ArrayType array || field.Type == null || TypeExpressions.Raw(field.Type) is not ArrayTypeRef { Length: var length })
        {
            Report($"The field '{field.Name}' has no value", field.SourceLocation);
            _il.Emit(OpCodes.Ldnull);
            return;
        }

        _il.Emit(OpCodes.Ldc_I4, length);
        _il.Emit(OpCodes.Newarr, array.ElementType);
    }

    /// <summary>
    /// The values the static fields start with, which the type initializer gives, in the order they are written. Returns
    /// the first and last instruction of each one, so that they can be put in the order they need each other.
    /// </summary>
    internal List<(FieldDefinition Field, Instruction First, Instruction Last)> EmitStaticInitializers(
        List<(TqField Field, FieldDefinition Definition)> pending)
    {
        var parts = new List<(FieldDefinition, Instruction, Instruction)>();
        foreach (var (field, definition) in pending.OrderBy(item => item.Field.SourceLocation.filePath, StringComparer.Ordinal)
                     .ThenBy(item => item.Field.SourceLocation.span.LineStart)
                     .ThenBy(item => item.Field.SourceLocation.span.ColStart))
        {
            var first = _il.Create(OpCodes.Nop);
            _il.Append(first);

            var host = TqHost(null, definition.DeclaringType);
            var fieldType = host != null ? Instantiate(definition.FieldType, [], host.GenericArguments) : definition.FieldType;
            if (field.Value != null) EmitValue(field.Value, fieldType);
            else EmitNewArray(field, fieldType);
            _il.Emit(OpCodes.Stsfld, host != null ? OnHost(_owner.Use(definition), host) : _owner.Use(definition));

            // What ends a protected region of the value ends here, whatever comes after.
            var last = _il.Create(OpCodes.Nop);
            _il.Append(last);
            parts.Add((definition, first, last));
        }

        return parts;
    }

    /// <summary>A local of the method that is not given back: a variable of the program, or what lives from one statement to another.</summary>
    private VariableDefinition NewVariable(TypeReference type)
    {
        var variable = new VariableDefinition(type);
        _method.Body.Variables.Add(variable);
        return variable;
    }

    /// <summary>The temporaries that the statements being emitted have taken, the innermost statement last.</summary>
    private readonly Stack<List<VariableDefinition>> _tempScopes = new();

    /// <summary>The temporaries that no statement has now, by type: the next one that asks for that type takes them before a new one is made.</summary>
    private readonly Dictionary<string, Stack<VariableDefinition>> _freeTemps = [];

    /// <summary>
    /// A temporary that is used in the statement that is being emitted and nowhere else: when the statement ends it is given back, and
    /// the next statement that needs a temporary of that type takes it instead of a new local. A temporary that is asked for outside of a
    /// statement is a local of the method (<see cref="NewVariable"/>).
    /// </summary>
    private VariableDefinition NewTemp(TypeReference type)
    {
        if (_tempScopes.Count == 0) return NewVariable(type);

        // A type is the same by its name: the types of the method that are written in two ways are two types that share what they are.
        var key = type.FullName;
        VariableDefinition variable;
        if (_freeTemps.TryGetValue(key, out var free) && free.Count > 0)
        {
            // A new local is zero (the method has `InitLocals`) and what was emitted counts on it (`ldloca; stfld Error` of a result that
            // has the rest of it as it is): a temporary that is taken again is as empty as that.
            variable = free.Pop();
            EmitZero(variable);
        }
        else variable = NewVariable(type);

        _tempScopes.Peek().Add(variable);
        return variable;
    }

    private void EmitZero(VariableDefinition variable)
    {
        switch (variable.VariableType)
        {
            // What is a managed pointer or an address is always stored before it is read.
            case ByReferenceType or PointerType:
                return;

            case var type when type.IsValueType || type is GenericParameter:
                _il.Emit(OpCodes.Ldloca, variable);
                _il.Emit(OpCodes.Initobj, type);
                return;

            default:
                _il.Emit(OpCodes.Ldnull);
                _il.Emit(OpCodes.Stloc, variable);
                return;
        }
    }

    private void BeginTemps() => _tempScopes.Push([]);

    private void EndTemps()
    {
        foreach (var variable in _tempScopes.Pop())
        {
            var key = variable.VariableType.FullName;
            if (!_freeTemps.TryGetValue(key, out var free)) _freeTemps[key] = free = new Stack<VariableDefinition>();
            free.Push(variable);
        }
    }

    /// <summary>An expression for the messages: what it is and the type the type checker gave it (`?` if none).</summary>
    private string Shape(IrExpression expression)
    {
        var text = expression switch
        {
            IrReference reference => NameOf(reference.Reference),
            IrAccess access       => $"{Shape(access.baseExpr)}.{NameOf(access.access.Reference)}",
            IrCall call           => $"a call of {Shape(call.callee)}",
            _                     => $"a {expression.GetType().Name}",
        };

        return $"'{text}' : {_types.Get(expression)?.ToString() ?? "?"}";
    }

    private static string NameOf(Ref reference) => reference switch
    {
        UnsolvedRef unsolved             => $"{unsolved.Value} (unresolved name)",
        FunctionGroupTypeReference group => $"{group.FunctionGroup.Name} (group of overloads)",
        FunctionTypeReference function   => function.Function.Name,
        _                                => reference.ToString() ?? reference.GetType().Name,
    };

    private TypeReference? TypeOfNode(IrExpression expression)
    {
        // A parameter that the inference left as a `ref` is a managed pointer, whatever the type of Tq says.
        if (expression is IrReference { Reference: ParameterReference { Parameter.Pointer: { IsBox: false } } parameter }
            && !GenericParameterTypeRef.IsTypeParameter(parameter.Parameter)
            && ParameterOf(parameter.Parameter).ParameterType is ByReferenceType byReference)
            return byReference;

        // The same for a local that is a `ref`.
        if (expression is IrReference { Reference: LocalReference named } && PointerSiteOf(named.Local) is { IsBox: false } && _types.Get(expression) is { } localType
            && _owner.ManagedPointerOf(localType) != null)
            return GetLocal(named.Local).VariableType;

        return _types.Get(expression) is { } type ? _owner.MapType(type, expression.Location) : null;
    }

    /// <summary>`destroy value`: the `Dispose` of the value, which is its destructor (a value is disposed in place, not a copy of it).</summary>
    private void EmitDelete(IrDelete @delete)
    {
        // A value that was moved to another place is not destroyed here: only the variable stops having it.
        if (!@delete.Moved) EmitDispose(@delete.Operand, skipNull: false);
        SetAlive(@delete.Operand, false);
    }

    /// <summary>
    /// The destruction of a variable that goes out of scope: `destroy`, unless the variable was deleted already (its flag) or is a reference
    /// that is null.
    /// </summary>
    private void EmitDestroy(IrDestroy destroy)
    {
        if (destroy.RequireValue)
        {
            EmitRequireValue(destroy);
            return;
        }

        if (EmitDestroyElements(destroy)) return;

        var skip = _il.Create(OpCodes.Nop);
        if (AliveFlag(destroy.Variable) is { } flag)
        {
            _il.Emit(OpCodes.Ldloc, flag);
            _il.Emit(OpCodes.Brfalse, skip);
        }

        EmitDispose(destroy.Variable, skipNull: true);
        _il.Append(skip);
    }

    /// <summary>
    /// The elements of an array declared with `∅` that have a destructor: the whole array is destroyed by a helper of the runtime that
    /// goes through the elements that have a value; an element that is replaced is destroyed if it has one.
    /// </summary>
    private bool EmitDestroyElements(IrDestroy destroy)
    {
        var runtime = _owner.Backend.Runtime;

        // An element that is going to be replaced: its bit says if there is a value to destroy.
        if (destroy.Variable is IrIndex { Indices.Length: 1 } element)
        {
            if (_elementIndex == null || IrVariables.KeyOf(element.Target) is not { } elementKey || !_elementBits.TryGetValue(elementKey, out var slot))
                return false;

            var skip = _il.Create(OpCodes.Nop);
            _il.Emit(OpCodes.Ldloc, slot.Bits);
            _il.Emit(OpCodes.Ldloc, _elementIndex);
            _il.Emit(OpCodes.Ldc_I4_6);
            _il.Emit(OpCodes.Shr);
            _il.Emit(OpCodes.Ldelem_I8);
            _il.Emit(OpCodes.Ldloc, _elementIndex);
            _il.Emit(OpCodes.Ldc_I4, 63);
            _il.Emit(OpCodes.And);
            _il.Emit(OpCodes.Shr_Un);
            _il.Emit(OpCodes.Ldc_I8, 1L);
            _il.Emit(OpCodes.And);
            _il.Emit(OpCodes.Brfalse, skip);
            EmitDispose(destroy.Variable, skipNull: true);
            _il.Append(skip);
            return true;
        }

        if (destroy.RequireValue || IrVariables.KeyOf(destroy.Variable) is not { } key || !_elementBits.TryGetValue(key, out var bits)) return false;

        if (StackBlockOf(destroy.Variable) is { } block)
        {
            var dispose = new GenericInstanceMethod(_target.ImportReference(runtime.DisposeBlock));
            dispose.GenericArguments.Add(block.Element);
            _il.Emit(OpCodes.Ldloc, block.Pointer);
            _il.Emit(OpCodes.Ldc_I4, block.Length);
            _il.Emit(OpCodes.Ldloc, bits.Bits);
            _il.Emit(OpCodes.Call, dispose);
            return true;
        }

        if (TypeOfNode(destroy.Variable) is not ArrayType array) return false;

        var elements = new GenericInstanceMethod(_target.ImportReference(runtime.DisposeElements));
        elements.GenericArguments.Add(array.ElementType);
        EmitValue(destroy.Variable, null);
        _il.Emit(OpCodes.Ldloc, bits.Bits);
        _il.Emit(OpCodes.Call, elements);
        return true;
    }

    private void EmitDispose(IrExpression operand, bool skipNull)
    {
        var type = TypeOfNode(operand);
        if (type == null) return;

        if (type.IsValueType)
        {
            EmitAddress(operand);
            _il.Emit(OpCodes.Constrained, type);
            _il.Emit(OpCodes.Callvirt, _owner.DisposeMethod());
            return;
        }

        EmitValue(operand, null);
        if (!skipNull)
        {
            _il.Emit(OpCodes.Callvirt, _owner.DisposeMethod());
            return;
        }

        var done = _il.Create(OpCodes.Nop);
        var call = _il.Create(OpCodes.Nop);
        _il.Emit(OpCodes.Dup);
        _il.Emit(OpCodes.Brtrue, call);
        _il.Emit(OpCodes.Pop);
        _il.Emit(OpCodes.Br, done);
        _il.Append(call);
        _il.Emit(OpCodes.Callvirt, _owner.DisposeMethod());
        _il.Append(done);
    }

    // ---- Arrays and slices

    private bool IsSlice(TypeReference? type, out GenericInstanceType slice) => _owner.IsSlice(type, out slice);

    private bool IsInlineArray(TypeReference? type, out (TypeReference Element, int Length) info)
    {
        info = default;
        return type != null && _owner.Backend.InlineArrayInfo.TryGetValue(type.FullName, out info);
    }

    /// <summary>The `[InlineArray]` on the stack as a `Slice<T>` over a copy of it that the function keeps (valid until the function returns).</summary>
    private GenericInstanceType EmitInlineArrayView(TypeReference inlineType, (TypeReference Element, int Length) info)
    {
        var held = NewTemp(inlineType);
        _il.Emit(OpCodes.Stloc, held);
        _il.Emit(OpCodes.Ldloca, held);
        _il.Emit(OpCodes.Conv_U);
        _il.Emit(OpCodes.Ldc_I4, info.Length);

        var slice = _owner.SliceOf(info.Element);
        _il.Emit(OpCodes.Newobj, _owner.SliceMember(slice, ".ctor", 2, candidate => candidate.Parameters[0].ParameterType is PointerType));
        return slice;
    }

    /// <summary>The `Slice<T>` or the `T[]` on the stack copied into a new value of the `[InlineArray]` type, which is left on the stack.</summary>
    private void EmitIntoInlineArray(TypeReference actual, TypeReference inlineType)
    {
        IsInlineArray(inlineType, out var info);
        var slice = _owner.SliceOf(info.Element);
        if (actual is ArrayType) EmitSliceFromView(actual, slice);

        var source = NewTemp(slice);
        _il.Emit(OpCodes.Stloc, source);

        var value = NewTemp(inlineType);
        _il.Emit(OpCodes.Ldloca, value);
        _il.Emit(OpCodes.Initobj, inlineType);

        _il.Emit(OpCodes.Ldloca, source);
        _il.Emit(OpCodes.Ldloca, value);
        _il.Emit(OpCodes.Conv_U);
        _il.Emit(OpCodes.Ldc_I4, info.Length);
        _il.Emit(OpCodes.Newobj, _owner.SliceMember(slice, ".ctor", 2, candidate => candidate.Parameters[0].ParameterType is PointerType));
        _il.Emit(OpCodes.Call, _owner.SliceMember(slice, "CopyTo", 1));
        _il.Emit(OpCodes.Ldloc, value);
    }

    private static bool IsViewOf(TypeReference? type, string name, out GenericInstanceType view)
    {
        view = (type as GenericInstanceType)!;
        return type is GenericInstanceType { ElementType.FullName: var full } && full == name;
    }

    /// <summary>
    /// The `T[]` of the `Slice<T>` on the stack: the array itself when the slice is all of one (what .NET does with it is seen by the
    /// slice, and nothing is copied), and a copy when it is a part of one or is raw memory.
    /// </summary>
    private void EmitSliceToArray(GenericInstanceType slice)
    {
        var held = NewTemp(slice);
        _il.Emit(OpCodes.Stloc, held);
        _il.Emit(OpCodes.Ldloca, held);
        _il.Emit(OpCodes.Call, _owner.SliceMember(slice, "AsArray", 0));
    }

    /// <summary>
    /// The `Slice<T>` on the stack as the view of .NET that is asked: `Span<T>`, `ReadOnlySpan<T>` or `ReadOnlyMemory<T>` (the
    /// conversions of the slice) or `Memory<T>` (its `Memory`, which a slice of raw memory does not have: it throws). False if
    /// `expected` is none of them.
    /// </summary>
    private bool EmitSliceView(GenericInstanceType slice, TypeReference expected)
    {
        if (expected is not GenericInstanceType { ElementType.FullName: var name and ("System.Span`1" or "System.ReadOnlySpan`1"
                or "System.ReadOnlyMemory`1" or "System.Memory`1") })
            return false;

        if (name == "System.Memory`1")
        {
            var held = NewTemp(slice);
            _il.Emit(OpCodes.Stloc, held);
            _il.Emit(OpCodes.Ldloca, held);
            _il.Emit(OpCodes.Call, _owner.SliceMember(slice, "get_Memory", 0));
            return true;
        }

        _il.Emit(OpCodes.Call, _owner.SliceMember(slice, "op_Implicit", 1,
            candidate => candidate.ReturnType is GenericInstanceType { ElementType.FullName: var returned } && returned == name));
        return true;
    }

    /// <summary>
    /// The `Span<T>`, `Memory<T>` or `T[]` on the stack as the `Slice<T>` it is expected as (the conversion of the slice, which is
    /// implicit: it is how a view of .NET is handled as a slice). False if `actual` is none of them.
    /// </summary>
    private bool EmitSliceFromView(TypeReference actual, GenericInstanceType slice)
    {
        string? view = actual switch
        {
            ArrayType => "T[]",
            GenericInstanceType { ElementType.FullName: "System.Span`1" } => "System.Span`1",
            GenericInstanceType { ElementType.FullName: "System.Memory`1" } => "System.Memory`1",
            _ => null,
        };
        if (view == null) return false;

        _il.Emit(OpCodes.Call, _owner.SliceMember(slice, "op_Implicit", 1, candidate => candidate.IsStatic
            && candidate.ReturnType is GenericInstanceType { ElementType.FullName: var returned } && returned == _owner.Backend.Runtime.SliceName
            && (view == "T[]" ? candidate.Parameters[0].ParameterType is ArrayType
                : candidate.Parameters[0].ParameterType is GenericInstanceType { ElementType.FullName: var parameter } && parameter == view)));
        return true;
    }

    /// <summary>`Slice<T>` of the array on the stack, which it refers to.</summary>
    private void EmitSliceOfArray(GenericInstanceType slice) =>
        _il.Emit(OpCodes.Newobj, _owner.SliceMember(slice, ".ctor", 1, candidate => candidate.Parameters[0].ParameterType is ArrayType));

    /// <summary>
    /// The `Slice<T>` on the stack becomes the `ref T` of the element whose index `emitIndex` leaves on the stack (its indexer, which
    /// is a `ref`: it is read with `ldobj` and written with `stobj`).
    /// </summary>
    private void EmitElementAddress(GenericInstanceType slice, Action emitIndex)
    {
        var temp = NewTemp(slice);
        _il.Emit(OpCodes.Stloc, temp);
        _il.Emit(OpCodes.Ldloca, temp);
        emitIndex();
        _il.Emit(OpCodes.Call, _owner.SliceMember(slice, "get_Item", 1));
    }

    /// <summary>
    /// The address of the `Slice<T>` that `target` is, to call what it has: of the variable itself when it is one (so the slice, which is a struct of
    /// a few words, is not copied to be read), otherwise of a temporary that has the value.
    /// </summary>
    private void EmitSliceAddress(IrExpression target, GenericInstanceType slice)
    {
        if (_types.Get(target) is SliceTypeRef
            && target is IrReference { Reference: LocalReference or ParameterReference or IrField } or IrAccess { access.Reference: IrField })
        {
            EmitAddress(target);
            return;
        }

        EmitValue(target, slice);
        var temp = NewTemp(slice);
        _il.Emit(OpCodes.Stloc, temp);
        _il.Emit(OpCodes.Ldloca, temp);
    }

    /// <summary>The `ref T` of the element of a slice (a variable or an expression) that `emitIndex` gives the index of.</summary>
    private void EmitSliceElement(IrExpression target, GenericInstanceType slice, Action emitIndex)
    {
        EmitSliceAddress(target, slice);
        emitIndex();
        _il.Emit(OpCodes.Call, _owner.SliceMember(slice, "get_Item", 1));
    }

    /// <summary>
    /// The `ref T` of the element of a block of memory (of the stack, of a field, of a parameter) that `emitIndex` gives the index of: its pointer, the index and
    /// the length that is known, with nothing made in between.
    /// </summary>
    private void EmitBlockElement((VariableDefinition Pointer, TypeReference Element, int Length) block, Action emitIndex)
    {
        _il.Emit(OpCodes.Ldloc, block.Pointer);
        emitIndex();
        _il.Emit(OpCodes.Ldc_I4, block.Length);

        var at = new GenericInstanceMethod(_target.ImportReference(_owner.Backend.Runtime.UnsafeAt));
        at.GenericArguments.Add(block.Element);
        _il.Emit(OpCodes.Call, at);
    }

    /// <summary>The length that the type of an array variable or parameter says, without making the array or reading it (nothing else of it is used).</summary>
    private int? KnownLengthOf(IrExpression expression)
    {
        if (_types.Get(expression) is not ArrayTypeRef { Length: > 0 and var length }) return null;

        return expression switch
        {
            IrReference { Reference: LocalReference } or IrLocal => length,
            IrReference { Reference: ParameterReference parameter } when !GenericParameterTypeRef.IsTypeParameter(parameter.Parameter) => length,
            _ => null,
        };
    }

    /// <summary>The length, as an `int`, of the array or the `Slice<T>` on the stack.</summary>
    private TypeReference EmitLength(TypeReference actual)
    {
        if (IsSlice(actual, out var slice))
        {
            var temp = NewTemp(slice);
            _il.Emit(OpCodes.Stloc, temp);
            _il.Emit(OpCodes.Ldloca, temp);
            _il.Emit(OpCodes.Ldfld, _owner.SliceLength(slice));
        }
        else
        {
            _il.Emit(OpCodes.Ldlen);
            _il.Emit(OpCodes.Conv_I4);
        }

        return Core("System.Int32");
    }

    /// <summary>A range as a value: a new `Tq.Range<T>`.</summary>
    private TypeReference? EmitRange(IrRange range)
    {
        if (_types.Get(range) is not { } type || _owner.MapType(type, range.Location) is not GenericInstanceType host)
        {
            Report("The type of this range is not known", range.Location);
            return null;
        }

        var element = host.GenericArguments[0];
        var int32 = Core("System.Int32");

        if (range.From != null) EmitValue(range.From, element);
        else EmitValue(new IrComptimeInt(range.Location, 0), element);

        if (range.To != null) EmitValue(range.To, element);

        if (range.Step != null) EmitValue(range.Step, int32);
        else _il.Emit(OpCodes.Ldc_I4_1);

        _il.Emit(OpCodes.Newobj, _owner.RangeConstructor(host, range.To != null ? 3 : 2));
        return host;
    }

    /// <summary>`slice[range]`: the part of the `Slice<T>` on the stack, or of the array, that the range names (`Slice<T>.Part`).</summary>
    private TypeReference EmitSliceOf(TypeReference actual, IrExpression range)
    {
        GenericInstanceType slice;
        if (actual is ArrayType array)
        {
            slice = _owner.SliceOf(array.ElementType);
            EmitSliceOfArray(slice);
        }
        else if (!IsSlice(actual, out slice))
        {
            Report("This value cannot be sliced", range.Location);
            return actual;
        }

        // It is called on the address of the slice, which is evaluated before the range.
        var temp = NewTemp(slice);
        _il.Emit(OpCodes.Stloc, temp);
        _il.Emit(OpCodes.Ldloca, temp);

        if (Emit(range, null) is GenericInstanceType { ElementType.FullName: var rangeName } counted && rangeName == _owner.Backend.Runtime.RangeName)
        {
            var part = new GenericInstanceMethod(_owner.SliceMember(slice, "Part", 1));
            part.GenericArguments.Add(counted.GenericArguments[0]);
            _il.Emit(OpCodes.Call, part);
        }
        else Report("A slice is taken with a range", range.Location);

        return slice;
    }

    /// <summary>Whether an index takes a part of its target (`a[range]`) and not one of its elements.</summary>
    private bool IsSlicing(IrIndex index) =>
        index.Indices is [var only]
        && (only is IrRange || CompilerStd.Types.IsRange(_types.Get(only), out _))
        && _types.Get(index.Target) is SliceTypeRef or ArrayTypeRef;

    private ParameterDefinition ParameterOf(TqParameter parameter)
    {
        // The parameters that are types are not parameters of the method: they are its generic parameters.
        var index = 0;
        foreach (var candidate in _function.Parameters ?? [])
        {
            if (GenericParameterTypeRef.IsTypeParameter(candidate))
            {
                if (ReferenceEquals(candidate, parameter))
                    throw new BackendError($"'{parameter.Name}' is a type: it exists only while compiling and has no value in .NET", _function.SourceLocation);
                continue;
            }

            if (ReferenceEquals(candidate, parameter) && index < _method.Parameters.Count) return _method.Parameters[index];
            index++;
        }

        throw new BackendError($"The parameter '{parameter.Name}' does not belong to '{_function.Name}'", _function.SourceLocation);
    }

    /// <summary>The variables that are arrays whose memory is a block of the stack: the pointer, the type of the elements and how many.</summary>
    private readonly Dictionary<IrLocal, (VariableDefinition Pointer, TypeReference Element, int Length)> _stackLocals = [];

    /// <summary>In a build for debugging: the `Slice<T>` the debugger shows for each array of the stack.</summary>
    private readonly Dictionary<IrLocal, VariableDefinition> _debugViews = [];

    /// <summary>The parameters that are `[N]T` passed whole (an `[InlineArray]`): the pointer to the copy the function has, the type of the elements and how many.</summary>
    private readonly Dictionary<ParameterDefinition, (VariableDefinition Pointer, TypeReference Element, int Length)> _parameterBlocks = [];

    private (VariableDefinition Pointer, TypeReference Element, int Length)? ParameterBlockOf(ParameterDefinition definition)
    {
        if (_parameterBlocks.TryGetValue(definition, out var known)) return known;
        if (!_owner.Backend.InlineArrayInfo.TryGetValue(definition.ParameterType.FullName, out var info)) return null;

        var block = (NewVariable(new PointerType(info.Element)), info.Element, info.Length);
        _parameterBlocks[definition] = block;
        return block;
    }

    /// <summary>The length of the array a variable is declared as (`let [4]u8 buffer`), if it is one.</summary>
    private int? ArrayLengthOf(IrLocal local) =>
        local.type != null && !IsUntypedConstant(local.type) && TypeExpressions.Raw(local.type) is ArrayTypeRef { Length: var length } ? length
        : _types.Get(local) is ArrayTypeRef { Length: var inferred } ? inferred
        : null;

    /// <summary>The block of the stack of the variable `expression` names, if it is an array that has one.</summary>
    private (VariableDefinition Pointer, TypeReference Element, int Length)? StackBlockOf(IrExpression expression)
    {
        if (expression is IrReference { Reference: ParameterReference parameter } && !GenericParameterTypeRef.IsTypeParameter(parameter.Parameter))
            return ParameterBlockOf(ParameterOf(parameter.Parameter));

        if (expression is IrReference { Reference: IrField { Field: TqField bare } }) return FieldBlockOf(bare, null);
        if (expression is IrAccess { access.Reference: IrField { Field: TqField member } } access) return FieldBlockOf(member, access.baseExpr);

        var local = expression switch
        {
            IrLocal declared => declared,
            IrReference { Reference: LocalReference reference } => reference.Local,
            _ => null,
        };

        if (local == null) return null;
        GetLocal(local);
        return _stackLocals.TryGetValue(local, out var block) ? block : null;
    }

    /// <summary>
    /// The memory of a field that is an `[InlineArray]` (a public `[N]T`): its address, kept pinned for as long as the method runs (an instance of a class
    /// may be moved by the garbage collector), as the pointer of a block. The address is taken where this is called, so what it is used for follows at once.
    /// </summary>
    private (VariableDefinition Pointer, TypeReference Element, int Length)? FieldBlockOf(TqField field, IrExpression? baseExpr)
    {
        if (!_owner.Backend.Definitions.TryGetValue(field, out var definition) || definition is not FieldDefinition { HasConstant: false } fieldDefinition
            || !IsInlineArray(fieldDefinition.FieldType, out var info))
            return null;

        var pinned = new VariableDefinition(new PinnedType(new ByReferenceType(fieldDefinition.FieldType)));
        _il.Body.Variables.Add(pinned);

        if (fieldDefinition.IsStatic)
        {
            _il.Emit(OpCodes.Ldsflda, _owner.Use(fieldDefinition));
        }
        else
        {
            EmitFieldReceiver(baseExpr, fieldDefinition.DeclaringType);
            var host = TqHost(baseExpr, fieldDefinition.DeclaringType);
            _il.Emit(OpCodes.Ldflda, host != null ? OnHost(_owner.Use(fieldDefinition), host) : _owner.Use(fieldDefinition));
        }

        _il.Emit(OpCodes.Stloc, pinned);
        _il.Emit(OpCodes.Ldloc, pinned);
        _il.Emit(OpCodes.Conv_U);

        var pointer = NewTemp(new PointerType(info.Element));
        _il.Emit(OpCodes.Stloc, pointer);
        return (pointer, info.Element, info.Length);
    }

    /// <summary>The `Slice<T>` over a block of the stack, with the pointer and the length of the array.</summary>
    private GenericInstanceType EmitBlockSlice((VariableDefinition Pointer, TypeReference Element, int Length) block)
    {
        var slice = _owner.SliceOf(block.Element);
        _il.Emit(OpCodes.Ldloc, block.Pointer);
        _il.Emit(OpCodes.Ldc_I4, block.Length);
        _il.Emit(OpCodes.Newobj, _owner.SliceMember(slice, ".ctor", 2, candidate => candidate.Parameters[0].ParameterType is PointerType));
        return slice;
    }

    /// <summary>The block is zeroed: where the array is declared, which a loop reaches again and again.</summary>
    private void EmitZeroBlock((VariableDefinition Pointer, TypeReference Element, int Length) block)
    {
        _il.Emit(OpCodes.Ldloc, block.Pointer);
        _il.Emit(OpCodes.Ldc_I4_0);
        _il.Emit(OpCodes.Ldc_I4, block.Length);
        _il.Emit(OpCodes.Sizeof, block.Element);
        _il.Emit(OpCodes.Mul);
        _il.Emit(OpCodes.Initblk);
    }

    /// <summary>
    /// The allocation of the blocks of the stack, at the start of the function (`localloc` needs an empty stack): once, so a loop that declares an array
    /// does not grow the stack. A block lives until the function returns: a slice of it that is kept longer is not valid (it is not checked).
    /// </summary>
    private void EmitStackBlocks()
    {
        if (_stackLocals.Count == 0 && _parameterBlocks.Count == 0) return;

        var first = _il.Body.Instructions[0];

        // The copy an `[InlineArray]` parameter is lives in the frame of the function: its address is the block (nothing moves it).
        foreach (var (definition, block) in _parameterBlocks)
        {
            _il.InsertBefore(first, _il.Create(OpCodes.Ldarga, definition));
            _il.InsertBefore(first, _il.Create(OpCodes.Conv_U));
            _il.InsertBefore(first, _il.Create(OpCodes.Stloc, block.Pointer));
        }

        foreach (var (local, block) in _stackLocals)
        {
            _il.InsertBefore(first, _il.Create(OpCodes.Ldc_I4, block.Length));
            _il.InsertBefore(first, _il.Create(OpCodes.Sizeof, block.Element));
            _il.InsertBefore(first, _il.Create(OpCodes.Mul));
            _il.InsertBefore(first, _il.Create(OpCodes.Conv_U));
            _il.InsertBefore(first, _il.Create(OpCodes.Localloc));
            _il.InsertBefore(first, _il.Create(OpCodes.Stloc, block.Pointer));

            if (_debugViews.TryGetValue(local, out var view))
            {
                _il.InsertBefore(first, _il.Create(OpCodes.Ldloc, block.Pointer));
                _il.InsertBefore(first, _il.Create(OpCodes.Ldc_I4, block.Length));
                _il.InsertBefore(first, _il.Create(OpCodes.Newobj,
                    _owner.SliceMember(_owner.SliceOf(block.Element), ".ctor", 2, candidate => candidate.Parameters[0].ParameterType is PointerType)));
                _il.InsertBefore(first, _il.Create(OpCodes.Stloc, view));
            }
        }
    }

    /// <summary>Whether a value of the type can live in memory the garbage collector does not see (no reference in it).</summary>
    internal static bool IsUnmanaged(TypeReference type, int depth = 0)
    {
        if (depth > 16) return false;

        switch (type)
        {
            case PointerType: return true;
            case GenericInstanceType or ByReferenceType or ArrayType or GenericParameter: return false;
        }

        if (type.FullName is "System.Boolean" or "System.Byte" or "System.SByte" or "System.Int16" or "System.UInt16" or "System.Int32"
            or "System.UInt32" or "System.Int64" or "System.UInt64" or "System.Single" or "System.Double" or "System.Char"
            or "System.IntPtr" or "System.UIntPtr")
            return true;

        TypeDefinition? definition;
        try { definition = type.Resolve(); }
        catch (AssemblyResolutionException) { return false; }

        if (definition is not { IsValueType: true }) return false;
        if (definition.IsEnum) return true;
        return definition.Fields.Where(field => !field.IsStatic).All(field => IsUnmanaged(field.FieldType, depth + 1));
    }

    private VariableDefinition GetLocal(IrLocal local)
    {
        if (_locals.TryGetValue(local, out var known)) return known;

        TypeReference type;
        if (local.type != null && !IsUntypedConstant(local.type))
        {
            type = _owner.MapExpression(local.type);
        }
        else if (_types.Get(local) is { } inferred)
        {
            type = _owner.MapType(inferred, local.Location);
        }
        else
        {
            Report($"The type of the variable '{local.name}' is not known", local.Location);
            type = Core("System.Object");
        }

        // A `*S` that the inference left as a `ref`: the variable is a managed pointer to the struct, where it is.
        if (PointerSiteOf(local) is { IsBox: false } && _owner.ManagedPointerOf(local.type != null ? TypeExpressions.Raw(local.type) : _types.Get(local)) is { } managed)
        {
            var byReference = NewVariable(managed);
            _locals[local] = byReference;
            NameVariable(byReference, local.name);
            return byReference;
        }

        // `[N]T` of unmanaged elements is a block of the stack of the function (`stackalloc`): the variable is a pointer to it.
        // A read-only variable has the value it is given as it is: it has no memory of its own.
        if (!local.IsReadOnly && type is ArrayType { Rank: 1 } storage && IsUnmanaged(storage.ElementType) && ArrayLengthOf(local) is { } blockLength)
        {
            var pointer = NewVariable(new PointerType(storage.ElementType));
            _locals[local] = pointer;
            _stackLocals[local] = (pointer, storage.ElementType, blockLength);

            // For debugging the variable shown is a `Slice<T>` over the block (the debugger shows a pointer as the address of its first element
            // only); the pointer itself is left without a name, so it is not listed.
            if (_owner.Backend.Debuggable)
            {
                var view = NewVariable(_owner.SliceOf(storage.ElementType));
                NameVariable(view, local.name);
                _debugViews[local] = view;
            }
            else NameVariable(pointer, local.name);
            return pointer;
        }

        var variable = NewVariable(type);
        _locals[local] = variable;
        NameVariable(variable, local.name);

        _referenced ??= IrScan.VariablesWithReference(_function.Body, _function.PointerLocals);
        if (type.IsValueType && _referenced.Contains(local) && _owner.Backend.RefBoxes.TryGetValue(ModuleEmitter.RefKey(type), out var boxType))
            _boxedLocals[local] = NewVariable(_owner.NestedOf(boxType, type));

        return variable;
    }

    /// <summary>What the inference says about the `*S` that is this local (or the struct that has its address taken); null if it is not one.</summary>
    private PointerSite? PointerSiteOf(IrLocal local) =>
        _function.PointerLocals.GetValueOrDefault((local.name, local.Location));

    /// <summary>The variable that holds the `Box` of a local that is a struct of a hierarchy; null for any other.</summary>
    private VariableDefinition? BoxOf(IrLocal local)
    {
        GetLocal(local);
        return _boxedLocals.GetValueOrDefault(local);
    }

    /// <summary>The `Box` of a variable: it points to the variable (which is where the struct is), kept in `box`.</summary>
    private void EmitNewBox(VariableDefinition value, VariableDefinition box)
    {
        var boxType = _owner.Backend.RefBoxes[ModuleEmitter.RefKey(value.VariableType)];
        _il.Emit(OpCodes.Ldloca, value);
        _il.Emit(OpCodes.Conv_U);
        _il.Emit(OpCodes.Newobj, _owner.MemberOf(
            boxType.Methods.FirstOrDefault(method => method.IsConstructor && method.Parameters.Count == 1 && method.Parameters[0].ParameterType.FullName.Contains("IntPtr"))
                ?? throw new BackendError($"{boxType.FullName} has no pointing constructor: " + string.Join(", ", boxType.Methods.Select(m => m.Name + "(" + string.Join(",", m.Parameters.Select(q => q.ParameterType.FullName)) + ")"))), box.VariableType));
        _il.Emit(OpCodes.Stloc, box);
    }

    /// <summary>A declaration with a value: it is stored in the variable, and then the `Box` points to it.</summary>
    private Target NewBoxTarget(VariableDefinition value, VariableDefinition box) => new(
        value.VariableType,
        0,
        () => { },
        () =>
        {
            _il.Emit(OpCodes.Stloc, value);
            EmitNewBox(value, box);
        },
        () => _il.Emit(OpCodes.Ldloc, value)
    );

    /// <summary>`const x = 1`: the type is the one of the value.</summary>
    private static bool IsUntypedConstant(IrExpression type) =>
        type is IrReference { Reference: TypeMetaReference { Type: GenericInstance { Arguments: [var inner] } instance } }
        && ReferenceEquals(instance.Definition, CompilerStd.Types.Const)
        && ModuleEmitter.IsUntyped(inner);

    private MethodReference Library(string typeName, string name, params string[] parameterTypes)
    {
        var type = _owner.Backend.Core.Find(typeName)
            ?? throw new BackendError($"The type '{typeName}' was not found in 'System.Runtime'");

        var method = type.Methods.FirstOrDefault(candidate => candidate.Name == name
                && candidate.Parameters.Count == parameterTypes.Length
                && candidate.Parameters.Select(parameter => parameter.ParameterType.FullName).SequenceEqual(parameterTypes)
            )
            ?? throw new BackendError($"The method '{typeName}.{name}' was not found in 'System.Runtime'");

        return _target.ImportReference(method);
    }

    // ---- Numbers

    private readonly record struct Num(bool Float, bool Signed, int Bits, bool Native);

    private static bool TryNum(TypeReference? type, out Num num)
    {
        switch (type?.FullName)
        {
            case "System.SByte": num = new Num(false, true, 8, false); return true;
            case "System.Byte": num = new Num(false, false, 8, false); return true;
            case "System.Int16": num = new Num(false, true, 16, false); return true;
            case "System.UInt16": num = new Num(false, false, 16, false); return true;
            case "System.Char": num = new Num(false, false, 16, false); return true;
            case "System.Int32": num = new Num(false, true, 32, false); return true;
            case "System.UInt32": num = new Num(false, false, 32, false); return true;
            case "System.Int64": num = new Num(false, true, 64, false); return true;
            case "System.UInt64": num = new Num(false, false, 64, false); return true;
            case "System.IntPtr": num = new Num(false, true, 0, true); return true;
            case "System.UIntPtr": num = new Num(false, false, 0, true); return true;
            case "System.Single": num = new Num(true, true, 32, false); return true;
            case "System.Double": num = new Num(true, true, 64, false); return true;
            default: num = default; return false;
        }
    }

    private static int Rank(Num num) => num.Float ? 1000 + num.Bits : num.Native ? 64 : num.Bits;

    /// <summary>An integer or decimal literal, as a value of the expected type (`i32` or `f64` when nothing is expected).</summary>
    private TypeReference EmitNumber(decimal value, bool isDecimal, TypeReference? expected, SourceLocation location)
    {
        var target = expected != null && TryNum(expected, out var num) ? expected : Core(isDecimal ? "System.Double" : "System.Int32");
        TryNum(target, out num);

        try
        {
            if (num.Float)
            {
                if (num.Bits == 32) _il.Emit(OpCodes.Ldc_R4, (float)value);
                else _il.Emit(OpCodes.Ldc_R8, (double)value);
            }
            else if (isDecimal)
            {
                Report($"The decimal literal {value} cannot be a '{target.FullName}'", location);
                _il.Emit(OpCodes.Ldc_I4_0);
            }
            else if (num.Native)
            {
                _il.Emit(OpCodes.Ldc_I4, unchecked((int)(long)value));
                _il.Emit(num.Signed ? OpCodes.Conv_I : OpCodes.Conv_U);
            }
            else if (num.Bits == 64)
            {
                _il.Emit(OpCodes.Ldc_I8, num.Signed ? (long)value : unchecked((long)(ulong)value));
            }
            else
            {
                _il.Emit(OpCodes.Ldc_I4, num.Signed ? (int)value : unchecked((int)(uint)value));
            }
        }
        catch (OverflowException)
        {
            Report($"The literal {value} does not fit '{target.FullName}'", location);
            _il.Emit(OpCodes.Ldc_I4_0);
        }

        return target;
    }

    /// <summary>The value of a constant of the metadata (a literal field of .NET, the case of an enum).</summary>
    private void EmitConstant(object? constant, SourceLocation? location)
    {
        switch (constant)
        {
            case null: _il.Emit(OpCodes.Ldnull); break;
            case bool boolean: _il.Emit(boolean ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0); break;
            case string text: _il.Emit(OpCodes.Ldstr, text); break;
            case char character: _il.Emit(OpCodes.Ldc_I4, (int)character); break;
            case sbyte or byte or short or ushort or int: _il.Emit(OpCodes.Ldc_I4, Convert.ToInt32(constant)); break;
            case uint unsigned: _il.Emit(OpCodes.Ldc_I4, unchecked((int)unsigned)); break;
            case long signed64: _il.Emit(OpCodes.Ldc_I8, signed64); break;
            case ulong unsigned64: _il.Emit(OpCodes.Ldc_I8, unchecked((long)unsigned64)); break;
            case float single: _il.Emit(OpCodes.Ldc_R4, single); break;
            case double number: _il.Emit(OpCodes.Ldc_R8, number); break;
            default:
                Report($"The constant '{constant}' cannot be emitted to .NET yet", location);
                _il.Emit(OpCodes.Ldnull);
            break;
        }
    }

    private void ConvertNumber(Num from, Num to)
    {
        if (to.Float)
        {
            if (from.Float && from.Bits == to.Bits) return;
            if (!from.Float && !from.Signed) _il.Emit(OpCodes.Conv_R_Un);
            _il.Emit(to.Bits == 32 ? OpCodes.Conv_R4 : OpCodes.Conv_R8);
            return;
        }

        if (to.Native)
        {
            if (from.Native) return;
            _il.Emit(from.Float || from.Signed ? OpCodes.Conv_I : OpCodes.Conv_U);
            return;
        }

        switch (to.Bits)
        {
            case 64:
                if (from.Bits == 64 && !from.Native && !from.Float) return;
                _il.Emit((from.Float ? to.Signed : from.Signed) ? OpCodes.Conv_I8 : OpCodes.Conv_U8);
                return;

            case 32:
                if (from.Bits <= 32 && !from.Native && !from.Float) return;
                _il.Emit(to.Signed ? OpCodes.Conv_I4 : OpCodes.Conv_U4);
                return;

            default:
                // What is already in range of the smaller type needs nothing.
                if (from is { Float: false, Native: false } && from.Bits == to.Bits && from.Signed == to.Signed) return;
                if (from is { Float: false, Native: false } && from.Bits < to.Bits && (to.Signed || !from.Signed)) return;

                if (to.Bits == 8) _il.Emit(to.Signed ? OpCodes.Conv_I1 : OpCodes.Conv_U1);
                else _il.Emit(to.Signed ? OpCodes.Conv_I2 : OpCodes.Conv_U2);
                return;
        }
    }

    // ---- Statements

    /// <summary>A statement, and where it is in the source: the debugger steps from one statement to the next.</summary>
    private void EmitStatement(IrNode node, SourceLocation? brace = null)
    {
        if (node is IrBody body)
        {
            EmitBlock(body);
            return;
        }

        var start = _il.Body.Instructions.Count;
        var outerBlock = _embeddedBlock;
        _embeddedBlock = null;
        BeginTemps();
        EmitStatementCode(node);
        EndTemps();
        var embeddedBlock = _embeddedBlock;
        _embeddedBlock = outerBlock;

        // `if` and `while` mark their condition (what the debugger stops at), a `size` choice is what it chooses, and the destruction that
        // is added at the end of a block is code that the programmer did not write.
        switch (node)
        {
            case IrIf or IrWhile or IrSizeChoiceStatement: break;
            // At the end of a block the first destruction is what the `}` stands for, the others go on from it (see EmitBlock).
            case IrDestroy when brace is { } closing: MarkStatement(start, closing); break;
            case IrDestroy when brace == null && _inBlockCleanup: break;
            case IrDestroy: MarkHidden(start); break;
            default: MarkStatement(start, node.location, embeddedBlock); break;
        }
    }

    /// <summary>The statements of a block `{ }`: the variables that it declares are valid there.</summary>
    private void EmitBlock(IrBody body)
    {
        // The first block that a statement has inside it (see MarkStatement).
        _embeddedBlock ??= body.location;

        var scope = BeginScope();

        // What the type checker adds at the end of a block (the destruction of its variables, the `defer`) is what the `}` stands for.
        var cleanup = body.Children.Count;
        while (cleanup > 0 && body.Children[cleanup - 1] is IrDestroy or IrDefer) cleanup--;

        for (var index = 0; index < body.Children.Count; index++)
        {
            SourceLocation? brace = null;
            if (index >= cleanup && CanStopAtEnd(body, cleanup))
            {
                // A destruction takes the `}` as its place (again, after a `defer`, which has a place of its own); a `defer` has the `}` before it.
                if (body.Children[index] is IrDestroy && (index == cleanup || body.Children[index - 1] is IrDefer)) brace = body.EndLocation;
                else if (index == cleanup) EndOfBlock(body, cleanup);
            }

            var outer = _inBlockCleanup;
            _inBlockCleanup = index >= cleanup && body.EndLocation != null;
            EmitStatement(body.Children[index], brace);
            _inBlockCleanup = outer;
        }

        if (cleanup == body.Children.Count) EndOfBlock(body, cleanup);
        EndScope(scope);
    }

    private SourceLocation? _embeddedBlock;

    /// <summary>The block whose `}` is marked where the `catch` ends instead (see EmitCatch).</summary>
    private IrBody? _bracedElsewhere;

    /// <summary>The code of the cleanup that is not hidden because it is what the `}` of the block stands for.</summary>
    private bool _inBlockCleanup;

    /// <summary>Whether the end of the block is a place to stop: it has a `}` of the source, and it is not left before by `return` or `break`.</summary>
    private bool CanStopAtEnd(IrBody body, int cleanup) =>
        body.EndLocation != null && !ReferenceEquals(body, _bracedElsewhere)
        && !(cleanup > 0 && body.Children[cleanup - 1] is IrReturnStatement or IrBreak or IrContinue);

    private void EndOfBlock(IrBody body, int cleanup)
    {
        if (CanStopAtEnd(body, cleanup)) MarkEndOfBlock(body.EndLocation!.Value);
    }

    private void EmitStatementCode(IrNode node)
    {
        switch (node)
        {
            case IrBody body:
                EmitBlock(body);
            break;

            case IrReturnStatement @return:
                EmitReturn(@return); break;

            case IrExpressionStatement statement:
                EmitDiscard(statement.Expression); break;

            case IrSizeChoiceStatement choice:
            {
                if (ChooseBySize(choice.Variants, variant => variant.Sizes, choice.Location) is { } chosen)
                    EmitStatement(chosen.Statement);
            } break;

            case IrIf @if:
                EmitIf(@if); break;

            case IrWhile @while:
                EmitWhile(@while); break;

            case IrFor @for:
                EmitFor(@for); break;

            case IrBreak { Value: not null } given:
                EmitCatchValue(given); break;

            case IrBreak @break:
                if (_breakTargets.Count == 0)
                {
                    Report("'break' outside of a loop", @break.Location);
                    break;
                }

                var loopEnd = _breakTargets.Peek();
                // The loop is around a `catch` that may be in the middle of an expression: what that one computed stays behind.
                if (_catches.TryPeek(out var inside) && _breakTargets.Count == inside.Loops) MarkEarlyLeave(_loopMarks[loopEnd]);
                if (@break.Cleanup != null) foreach (var cleanup in @break.Cleanup) EmitStatement(cleanup);
                _il.Emit(_leftByBreak.Contains(loopEnd) ? OpCodes.Leave : OpCodes.Br, loopEnd);
            break;

            case IrContinue @continue:
                if (_continueTargets.Count == 0)
                {
                    Report("'continue' outside of a loop", @continue.Location);
                    break;
                }

                var loopNext = _continueTargets.Peek();
                var loopOut = _breakTargets.Peek();
                // The loop is around a `catch` that may be in the middle of an expression: what that one computed stays behind.
                if (_catches.TryPeek(out var around) && _breakTargets.Count == around.Loops) MarkEarlyLeave(_loopMarks[loopOut]);
                if (@continue.Cleanup != null) foreach (var cleanup in @continue.Cleanup) EmitStatement(cleanup);
                _il.Emit(OpCodes.Br, loopNext);
            break;

            case IrDefer defer:
                EmitDefer(defer);
                break;

            case IrDelete @delete:
                EmitDelete(@delete); break;

            case IrDestroy destroy:
                EmitDestroy(destroy); break;

            case IrExpression expression:
                EmitDiscard(expression); break;

            default:
                Report($"The node {node.GetType().Name} cannot be emitted to .NET yet", node.location); break;
        }
    }

    private void EmitDiscard(IrExpression expression)
    {
        if (Emit(expression, null, discard: true) != null) _il.Emit(OpCodes.Pop);
    }

    private void EmitIf(IrIf statement)
    {
        var otherwise = _il.Create(OpCodes.Nop);

        var conditionStart = _il.Body.Instructions.Count;
        EmitValue(statement.Condition, Core("System.Boolean"));
        MarkStatement(conditionStart, statement.Condition.Location);
        _il.Emit(OpCodes.Brfalse, otherwise);
        EmitStatement(statement.Then);

        if (statement.Else == null)
        {
            AppendJoin(otherwise);
            return;
        }

        var end = _il.Create(OpCodes.Nop);
        _il.Emit(OpCodes.Br, end);
        AppendJoin(otherwise);
        EmitStatement(statement.Else);
        AppendJoin(end);
    }

    /// <summary>The declaration runs once; the condition is tested before each turn and the step runs after it.</summary>
    private void EmitWhile(IrWhile loop)
    {
        var start = _il.Create(OpCodes.Nop);
        var end = _il.Create(OpCodes.Nop);
        var next = _il.Create(OpCodes.Nop);

        if (loop.Declaration != null) EmitDiscard(loop.Declaration);

        _il.Append(start);
        MarkStatement(_il.Body.Instructions.Count - 1, loop.Condition.Location);
        EmitValue(loop.Condition, Core("System.Boolean"));
        _il.Emit(OpCodes.Brfalse, end);

        PushLoop(end, next);
        EmitStatement(loop.Body);
        _breakTargets.Pop();
        _continueTargets.Pop();

        AppendJoin(next);
        if (loop.Step != null) EmitDiscard(loop.Step);
        _il.Emit(OpCodes.Br, start);
        AppendJoin(end);
    }

    private IrStatement[]? _returnCleanup;
    private bool _returnThrows;

    /// <summary>
    /// `ret`: the value on the stack is kept while the variables that go out of scope are destroyed (what `return` carries, see
    /// `IrReturnStatement.Cleanup`).
    /// </summary>
    private void EmitRet()
    {
        if (_returnCleanup is { Length: > 0 } cleanup)
        {
            _returnCleanup = null;
            EmitReturnThrough(cleanup, _returnThrows);
            return;
        }

        EmitReturnValue();
    }

    /// <summary>
    /// A block of the finalization of the function: destroys one variable and goes on to the one around it (the one that was declared before it),
    /// and the outermost goes on to the return. The exits of the function share them: a `return` or a `try` that leaves goes to the block of the
    /// innermost variable that is alive where it is, so the code that destroys is not repeated in each one of them.
    /// </summary>
    private sealed class FinalizationBlock(IrStatement action, FinalizationBlock? outer)
    {
        public IrStatement Action { get; } = action;
        public FinalizationBlock? Outer { get; } = outer;
        public Instruction Label { get; } = Instruction.Create(OpCodes.Nop);
    }

    private readonly Dictionary<(FinalizationBlock?, IrStatement), FinalizationBlock> _finalization = new(new BlockKeyComparer());
    private readonly List<FinalizationBlock> _finalizationOrder = [];

    private sealed class BlockKeyComparer : IEqualityComparer<(FinalizationBlock?, IrStatement)>
    {
        public bool Equals((FinalizationBlock?, IrStatement) x, (FinalizationBlock?, IrStatement) y) =>
            ReferenceEquals(x.Item1, y.Item1) && ReferenceEquals(x.Item2, y.Item2);

        public int GetHashCode((FinalizationBlock?, IrStatement) key) =>
            HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(key.Item1), System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(key.Item2));
    }

    /// <summary>With the value to return on the stack: keeps it, and goes to the finalization of what `cleanup` has (the innermost first).</summary>
    private void EmitReturnThrough(IrStatement[] cleanup, bool isError)
    {
        FinalizationBlock? block = null;
        for (var index = cleanup.Length - 1; index >= 0; index--)
        {
            if (!_finalization.TryGetValue((block, cleanup[index]), out var next))
            {
                next = new FinalizationBlock(cleanup[index], block);
                _finalization[(block, cleanup[index])] = next;
                _finalizationOrder.Add(next);
            }

            block = next;
        }

        var returned = ReturnType;
        if (!IsVoid(returned))
        {
            _exitValue ??= NewVariable(returned);
            _il.Emit(OpCodes.Stloc, _exitValue);
        }

        // The `errdefer` of the exit run only if the function leaves by an error: `throw` and `try` do, and a `return` does if the `!T` it gives has one.
        if (cleanup.Any(action => action is IrDefer { OnlyOnError: true }))
        {
            _failing ??= NewVariable(Core("System.Boolean"));
            if (isError)
            {
                _il.Emit(OpCodes.Ldc_I4_1);
                _il.Emit(OpCodes.Stloc, _failing);
            }
            else if (_exitValue != null && IsFailable(returned, out _))
            {
                var done = _il.Create(OpCodes.Nop);
                _il.Emit(OpCodes.Ldloca, _exitValue);
                _il.Emit(OpCodes.Ldfld, FailableField(returned, "Error"));
                _il.Emit(OpCodes.Brfalse, done);
                _il.Emit(OpCodes.Ldc_I4_1);
                _il.Emit(OpCodes.Stloc, _failing);
                _il.Append(done);
            }
        }

        _exit ??= _il.Create(OpCodes.Nop);
        _il.Emit(_protected > 0 ? OpCodes.Leave : OpCodes.Br, block!.Label);
    }

    /// <summary>Whether the function is being left by an error: what the `errdefer` look at (set where the exit is, see EmitReturnThrough).</summary>
    private VariableDefinition? _failing;

    /// <summary>
    /// A `defer` where it runs, at an exit of the block. An `errdefer` is only at the exits that are errors of the function, in the finalization,
    /// and it is skipped when the exit is not one.
    /// </summary>
    private void EmitDefer(IrDefer defer)
    {
        var skip = _il.Create(OpCodes.Nop);

        if (defer.OnlyOnError && _failing != null)
        {
            _il.Emit(OpCodes.Ldloc, _failing);
            _il.Emit(OpCodes.Brfalse, skip);
        }

        if (defer.Error is { } binding && _exitValue != null)
        {
            var named = GetLocal(binding);
            _boxedLocals.Remove(binding);
            _il.Emit(OpCodes.Ldloca, _exitValue);
            _il.Emit(OpCodes.Ldfld, FailableField(ReturnType, "Error"));
            _il.Emit(OpCodes.Stloc, named);
        }

        EmitStatement(defer.Body);
        _il.Append(skip);
    }

    /// <summary>The blocks of the finalization, at the end of the function; the outermost of them goes to the return.</summary>
    private void EmitFinalization()
    {
        // Emitting a block can make others (nothing that destroys returns, but a `catch` in it might).
        for (var index = 0; index < _finalizationOrder.Count; index++)
        {
            var block = _finalizationOrder[index];
            _il.Append(block.Label);
            EmitStatement(block.Action);
            _il.Emit(OpCodes.Br, block.Outer?.Label ?? _exit!);
        }
    }

    private void EmitReturn(IrReturnStatement statement)
    {
        // Inside a `catch` there may be values on the stack.
        if (_catches.Count > 0) MarkEarlyLeave();

        // A `catch` in the value may have a `return` of its own.
        var (outer, outerThrows) = (_returnCleanup, _returnThrows);
        (_returnCleanup, _returnThrows) = (statement.Cleanup, statement.Throws);
        try { EmitReturnStatement(statement); }
        finally { (_returnCleanup, _returnThrows) = (outer, outerThrows); }
    }

    private void EmitReturnStatement(IrReturnStatement statement)
    {
        var returnType = ReturnType;

        // `throw e`: a `!T` with the error.
        if (statement.Throws)
        {
            if (!IsFailable(returnType, out _))
            {
                Report("'throw' returns an error from the function, which has to return a '!T'", statement.Location);
                return;
            }

            var thrown = NewTemp(returnType);
            _il.Emit(OpCodes.Ldloca, thrown);
            EmitValue(statement.ReturnValue!, ErrorType);
            _il.Emit(OpCodes.Stfld, FailableField(returnType, "Error"));
            _il.Emit(OpCodes.Ldloc, thrown);
            EmitRet();
            return;
        }

        if (statement.ReturnValue == null)
        {
            if (IsVoid(returnType)) EmitRet();
            else EmitDefaultReturn();
            return;
        }

        // `return f()` where `f` gives nothing.
        if (IsVoid(returnType))
        {
            EmitDiscard(statement.ReturnValue);
            EmitRet();
            return;
        }

        // A `!T` as the one the function returns is returned as it is.
        if (IsFailable(returnType, out _) && _types.Get(statement.ReturnValue) is { } given
            && _owner.MapType(given, statement.ReturnValue.Location).FullName == returnType.FullName)
        {
            EmitValue(statement.ReturnValue, returnType);
            EmitRet();
            return;
        }

        // `!T` is returned as a `T` and wrapped: no error.
        if (IsFailable(returnType, out var result))
        {
            if (IsVoid(result))
            {
                EmitDiscard(statement.ReturnValue);
                EmitDefaultReturn();
                return;
            }

            var wrapper = NewTemp(returnType);
            var value = _owner.Backend.Runtime.FailableOf.Fields.First(field => field.Name == "Value");

            _il.Emit(OpCodes.Ldloca, wrapper);
            EmitValue(statement.ReturnValue, result);
            _il.Emit(OpCodes.Stfld, new CecilField(value.Name, value.FieldType, returnType));
            _il.Emit(OpCodes.Ldloc, wrapper);
            EmitRet();
            return;
        }

        EmitValue(statement.ReturnValue, returnType);
        EmitRet();
    }

    /// <summary>The value of `return` with nothing to say: a `Tq.Failable` with no error.</summary>
    private void EmitDefaultReturn()
    {
        var returnType = ReturnType;
        if (IsVoid(returnType))
        {
            EmitRet();
            return;
        }

        var empty = NewTemp(returnType);
        _il.Emit(OpCodes.Ldloca, empty);
        _il.Emit(OpCodes.Initobj, returnType);
        _il.Emit(OpCodes.Ldloc, empty);
        EmitRet();
    }

    /// <summary>What the function gives: the result of the method, or what it gives through `out`.</summary>
    private TypeReference ReturnType =>
        _owner.Backend.OutResults.TryGetValue(_method, out var result) ? result : _method.ReturnType;

    /// <summary>With the value on the stack, returns it.</summary>
    private void EmitReturnValue()
    {
        // Inside a `try` there is no `ret`: the value waits in a variable and the end of the method returns it.
        if (_protected > 0)
        {
            var returned = ReturnType;
            if (!IsVoid(returned))
            {
                _exitValue ??= NewVariable(returned);
                _il.Emit(OpCodes.Stloc, _exitValue);
            }

            _il.Emit(OpCodes.Leave, _exit ??= _il.Create(OpCodes.Nop));
            return;
        }

        if (_owner.Backend.OutResults.TryGetValue(_method, out var type))
        {
            var value = NewTemp(type);
            _il.Emit(OpCodes.Stloc, value);
            _il.Emit(OpCodes.Ldarg, _method.Parameters[^1]);
            _il.Emit(OpCodes.Ldloc, value);
            _il.Emit(OpCodes.Stobj, type);
        }

        _il.Emit(OpCodes.Ret);
    }

    // ---- Expressions

    /// <summary>
    /// `null` of a `?T`: a reference is `ldnull`; for a value, `?T` is a `Nullable<T>`, which is empty when it is all zeros.
    /// The type is the one that is expected, or the one the type checker gave this `null`.
    /// </summary>
    private TypeReference EmitNull(IrNull nothing, TypeReference? expected)
    {
        var type = expected;
        if (type == null && _types.Get(nothing) is { } given and not NullTypeRef) type = _owner.MapType(given, nothing.Location);

        switch (type)
        {
            // The null of an `UnsafePtr(T)` is the pointer 0.
            case PointerType:
                _il.Emit(OpCodes.Ldc_I4_0);
                _il.Emit(OpCodes.Conv_U);
                return type;

            case { IsValueType: true }:
            {
                var empty = NewTemp(type);
                _il.Emit(OpCodes.Ldloca, empty);
                _il.Emit(OpCodes.Initobj, type);
                _il.Emit(OpCodes.Ldloc, empty);
                return type;
            }

            default:
                _il.Emit(OpCodes.Ldnull);
                return type ?? Core("System.Object");
        }

    }

    /// <summary>Emits the expression; the type of what it left on the stack, or null if it left nothing.</summary>
    private TypeReference? Emit(IrExpression expression, TypeReference? expected, bool discard = false)
    {
        switch (expression)
        {
            case IrComptimeInt integer:
                // `u8.max` is an integer constant that already has its type; a literal takes the one it is expected to be.
                if (_types.Get(integer) is { } sized and not ComptimeIntegerTypeRef) expected = _owner.MapType(sized, integer.Location);
                return EmitInteger(integer.BigInteger, expected, integer.Location);

            case IrComptimeDecimal number:
                return EmitNumber(number.Value, true, expected, number.Location);

            case IrComptimeBool boolean:
                _il.Emit(boolean.Value ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                return Core("System.Boolean");

            case IrStringConstant text:
                _il.Emit(OpCodes.Ldstr, text.Value);
                return Core("System.String");

            case IrCharConstant character:
            {
                var rune = Core(RuneType);
                _il.Emit(OpCodes.Ldc_I4, character.CodePoint);
                _il.Emit(OpCodes.Newobj, Library(RuneType, ".ctor", "System.Int32"));
                return rune;
            }

            case IrNull nothing: return EmitNull(nothing, expected);

            case IrSizeChoice choice:
                return ChooseBySize(choice.Variants, variant => variant.Sizes, choice.Location) is { } picked
                    ? Emit(picked.Expression, expected, discard)
                    : null;

            case IrStringConcat concat: return EmitConcat(concat);
            case IrReference reference: return EmitReference(reference);
            case IrAccess access: return EmitAccess(access);
            case IrCall call: return EmitCall(call, discard);
            case IrNew creation: return EmitNew(creation);
            case IrConvert conversion: return EmitConvert(conversion);
            case IrAssign assign: return EmitAssign(assign, discard);
            case IrFunctionDelegate function: return EmitFunctionDelegate(function);
            case IrDelegateChain chain: return EmitDelegateChain(chain);
            case IrLogical logical: return EmitLogical(logical);
            case IrConditional conditional: return EmitConditional(conditional, expected);
            case IrBinary binary: return EmitBinary(binary);
            case IrUnary unary: return EmitUnary(unary, expected, discard);
            case IrIndex index: return EmitIndex(index);
            case IrArray array: return EmitArray(array);
            case IrRange range: return EmitRange(range);
            case IrAddressOf addressOf: return EmitAddressOf(addressOf);
            case IrMatch match: return EmitMatch(match, expected, discard);
            case IrTypeTest test: return EmitTypeTest(test);
            case IrCatch caught: return EmitCatch(caught, discard);

            // `let T x`: the variable only exists.
            case IrLocal local:
            {
                var variable = GetLocal(local);
                if (_stackLocals.TryGetValue(local, out var declaredBlock)) EmitZeroBlock(declaredBlock);
                if (BoxOf(local) is { } declaredBox) EmitNewBox(variable, declaredBox);

                // An array exists as soon as it is declared: memory with room for all of its elements.
                if (local.type != null && TypeExpressions.Raw(local.type) is ArrayTypeRef { Length: var length }
                    && variable.VariableType is ArrayType storage)
                {
                    _il.Emit(OpCodes.Ldc_I4, length);
                    _il.Emit(OpCodes.Newarr, storage.ElementType);
                    _il.Emit(OpCodes.Stloc, variable);
                }

                // There is no value to destroy until one is assigned.
                DeclareInitializedBit(local);
                SetAlive(local, false);
                return null;
            }

            default:
                Report($"The expression {expression.GetType().Name} cannot be emitted to .NET yet", expression.Location);
                return null;
        }
    }

    /// <summary>The expression as a value of the expected type (converted if it takes a conversion).</summary>
    private TypeReference EmitValue(IrExpression expression, TypeReference? expected)
    {
        // `[a, b, c]` of constants where an `[InlineArray]` is wanted: the value is made with its elements stored in place, with no array in between.
        if (expression is IrArray { Elements: var constants } && constants.Length > 0 && constants.All(IsConstantElement)
            && IsInlineArray(expected, out var wanted) && wanted.Length == constants.Length)
        {
            var value = NewTemp(expected!);
            for (var i = 0; i < constants.Length; i++)
            {
                _il.Emit(OpCodes.Ldloca, value);
                if (i != 0)
                {
                    _il.Emit(OpCodes.Ldc_I4, i);
                    _il.Emit(OpCodes.Conv_I);
                    _il.Emit(OpCodes.Sizeof, wanted.Element);
                    _il.Emit(OpCodes.Mul);
                    _il.Emit(OpCodes.Add);
                }

                EmitValue(constants[i], wanted.Element);
                _il.Emit(OpCodes.Stobj, wanted.Element);
            }

            _il.Emit(OpCodes.Ldloc, value);
            return expected!;
        }

        var actual = Emit(expression, expected);
        if (actual == null)
        {
            Report("This expression has no value", expression.Location);
            return expected ?? Core("System.Object");
        }

        return Coerce(actual, expected);
    }

    /// <summary>With a value of the type `actual` on the stack, makes it one of the expected type.</summary>
    private TypeReference Coerce(TypeReference actual, TypeReference? expected)
    {
        if (expected != null && actual.FullName == expected.FullName) return actual;

        // An `[InlineArray]` the code reads (what a function returns): a slice over a copy of it that the function has.
        if (IsInlineArray(actual, out var inlineActual))
        {
            actual = EmitInlineArrayView(actual, inlineActual);
            if (expected == null || actual.FullName == expected.FullName) return actual;
        }

        if (expected == null) return actual;

        // `[N]T` where it is passed whole or returned: the elements are copied into a value of the `[InlineArray]`.
        if (IsInlineArray(expected, out _) && (IsSlice(actual, out _) || actual is ArrayType))
        {
            EmitIntoInlineArray(actual, expected);
            return expected;
        }

        // The array, the `Span<T>` and the `Memory<T>` of .NET (what it gives and takes) are handled as the slice of Tq.
        if (IsSlice(expected, out var wrapper) && EmitSliceFromView(actual, wrapper)) return expected;

        // A slice where .NET asks for a view of one: `Span<T>`, `ReadOnlySpan<T>`, `Memory<T>` or `ReadOnlyMemory<T>`.
        if (IsSlice(actual, out var sliced) && EmitSliceView(sliced, expected)) return expected;

        // The array the slice is of, which is a copy unless it is all of one (a change made by .NET is not seen then).
        if (IsSlice(actual, out var viewed) && expected is ArrayType)
        {
            EmitSliceToArray(viewed);
            return expected;
        }

        // The struct that a reference has, where a `ref S` is expected.
        if (expected is ByReferenceType { ElementType: var pointee } && IsRefInterface(actual)
            && _owner.Backend.RefGetters.TryGetValue(ModuleEmitter.RefKey(pointee), out var valueGetter))
        {
            _il.Emit(OpCodes.Callvirt, _owner.MemberOf(valueGetter, actual));
            return expected;
        }

        // `*D` as `*B` needs nothing (the class of D extends the one of B); `x as *D` is a cast.
        if (IsRefInterface(expected) && IsRefInterface(actual))
        {
            _il.Emit(OpCodes.Castclass, expected);
            return expected;
        }

        // A struct of a hierarchy as the one it extends: a copy of the part that is the base.
        if (actual.IsValueType && expected.IsValueType && actual.FullName != expected.FullName
            && _owner.Backend.BaseFields.ContainsKey(actual.FullName))
        {
            var copy = NewTemp(actual);
            _il.Emit(OpCodes.Stloc, copy);
            _il.Emit(OpCodes.Ldloca, copy);
            EmitBasePath(actual, expected);
            _il.Emit(OpCodes.Ldobj, expected);
            return expected;
        }

        // `x as string`: whatever it is, its text (a null gives an empty one).
        if (expected.FullName == "System.String")
        {
            if (actual.IsValueType || actual is GenericParameter) _il.Emit(OpCodes.Box, actual);
            _il.Emit(OpCodes.Call, Library("System.Convert", "ToString", "System.Object"));
            return expected;
        }

        // `char` is a `Rune`: a number takes its codepoint (`c as u32`), and a number becomes one with a check that it is a valid codepoint.
        if (actual.FullName == RuneType && TryNum(expected, out var toNumber))
        {
            var value = NewTemp(actual);
            _il.Emit(OpCodes.Stloc, value);
            _il.Emit(OpCodes.Ldloca, value);
            _il.Emit(OpCodes.Call, Library(RuneType, "get_Value"));
            ConvertNumber(new Num(false, true, 32, false), toNumber);
            return expected;
        }

        if (expected.FullName == RuneType && TryNum(actual, out var fromNumber))
        {
            ConvertNumber(fromNumber, new Num(false, true, 32, false));
            _il.Emit(OpCodes.Newobj, Library(RuneType, ".ctor", "System.Int32"));
            return expected;
        }

        if (TryNum(actual, out var from) && TryNum(expected, out var to)) ConvertNumber(from, to);
        else if ((actual.IsValueType || actual is GenericParameter) && !expected.IsValueType) _il.Emit(OpCodes.Box, actual);
        // `&x` of a struct by value (an address) where a protocol is expected: the protocol of a copy of it.
        else if (actual is ByReferenceType { ElementType: { IsValueType: true } valueUnder } && expected is not ByReferenceType && !expected.IsValueType)
        {
            _il.Emit(OpCodes.Ldobj, valueUnder);
            _il.Emit(OpCodes.Box, valueUnder);
        }

        return expected;
    }

    private TypeReference? EmitConvert(IrConvert conversion)
    {
        var target = _owner.MapExpression(conversion.toType);

        switch (target)
        {
            // A `T` that becomes a `?T` (`Nullable<T>`, for a value) or a `!T` (`Tq.Failable<T>`, with no error).
            case GenericInstanceType { ElementType.FullName: "System.Nullable`1" } nullable:
            {
                var emitted = EmitValue(conversion.Expression, nullable.GenericArguments[0]);
                if (emitted.FullName != target.FullName)
                    _il.Emit(OpCodes.Newobj, _owner.GenericMember("System.Nullable`1", nullable, ".ctor", 1));
                return target;
            }

            case GenericInstanceType failable when failable.ElementType.FullName == _owner.Backend.Runtime.FailableOfName:
            {
                var emitted = EmitValue(conversion.Expression, failable.GenericArguments[0]);
                if (emitted.FullName == target.FullName) return target;

                var wrapperValue = NewTemp(emitted);
                _il.Emit(OpCodes.Stloc, wrapperValue);

                var wrapper = NewTemp(target);
                var field = _owner.Backend.Runtime.FailableOf.Fields.First(candidate => candidate.Name == "Value");
                _il.Emit(OpCodes.Ldloca, wrapper);
                _il.Emit(OpCodes.Ldloc, wrapperValue);
                _il.Emit(OpCodes.Stfld, new CecilField(field.Name, field.FieldType, target));
                _il.Emit(OpCodes.Ldloc, wrapper);
                return target;
            }
            default:
                EmitValue(conversion.Expression, target);
                return target;
        }

    }

    private const string RuneType = "System.Text.Rune";

    private const string InterpolationHandler = "System.Runtime.CompilerServices.DefaultInterpolatedStringHandler";

    /// <summary>
    /// An interpolated string, as Roslyn compiles one: `String.Concat` when it is up to four strings, and a
    /// `DefaultInterpolatedStringHandler` otherwise, which takes each value with its own type (nothing is boxed to be formatted).
    /// </summary>
    private TypeReference EmitConcat(IrStringConcat concat)
    {
        if (concat.Parts.Length is > 0 and <= 4 && concat.Formats == null && concat.Parts.All(IsString)) return EmitStringConcat(concat.Parts);

        var handler = NewTemp(Core(InterpolationHandler));
        var literalLength = concat.Parts.OfType<IrStringConstant>().Sum(constant => constant.Value.Length);
        var formattedCount = concat.Parts.Count(part => part is not IrStringConstant);

        _il.Emit(OpCodes.Ldloca, handler);
        _il.Emit(OpCodes.Ldc_I4, literalLength);
        _il.Emit(OpCodes.Ldc_I4, formattedCount);
        _il.Emit(OpCodes.Call, Library(InterpolationHandler, ".ctor", "System.Int32", "System.Int32"));

        for (var i = 0; i < concat.Parts.Length; i++)
        {
            var part = concat.Parts[i];
            _il.Emit(OpCodes.Ldloca, handler);

            if (part is IrStringConstant textConstant && concat.Formats?[i] == null)
            {
                _il.Emit(OpCodes.Ldstr, textConstant.Value);
                _il.Emit(OpCodes.Call, Library(InterpolationHandler, "AppendLiteral", "System.String"));
            }
            else EmitAppendFormatted(part, concat.Formats?[i]);
        }

        _il.Emit(OpCodes.Ldloca, handler);
        _il.Emit(OpCodes.Call, Library(InterpolationHandler, "ToStringAndClear"));
        return Core("System.String");
    }

    private bool IsString(IrExpression part) =>
        part is IrStringConstant
        || (_types.Get(part) is { } type && _owner.MapType(type, part.Location).FullName == "System.String");

    /// <summary>`String.Concat` of strings; one alone is itself, or empty when it is null.</summary>
    private TypeReference EmitStringConcat(IrExpression[] parts)
    {
        var text = Core("System.String");
        foreach (var part in parts) EmitValue(part, text);

        if (parts.Length > 1)
            _il.Emit(OpCodes.Call, Library("System.String", "Concat", Enumerable.Repeat("System.String", parts.Length).ToArray()));
        else if (parts[0] is not IrStringConstant)
        {
            var end = _il.Create(OpCodes.Nop);
            _il.Emit(OpCodes.Dup);
            _il.Emit(OpCodes.Brtrue, end);
            _il.Emit(OpCodes.Pop);
            _il.Emit(OpCodes.Ldstr, "");
            _il.Append(end);
        }

        return text;
    }

    /// <summary>
    /// A value of an interpolated string, with the handler already on the stack. What Tq writes differently from .NET
    /// (booleans, arrays, slices, and what is only known when the program runs) becomes a string in `Tq.TqFormatter`;
    /// the other values go to the handler as they are.
    /// </summary>
    private void EmitAppendFormatted(IrExpression part, IrFormatStage[]? stages = null)
    {
        var type = Emit(part, null);
        if (type == null)
        {
            Report("This expression has no value", part.Location);
            _il.Emit(OpCodes.Ldnull);
            type = Core("System.String");
        }

        var runtime = _owner.Backend.Runtime;
        if (IsInlineArray(type, out var inlineArray)) type = EmitInlineArrayView(type, inlineArray);

        // With the format that was written (`\{x | width = 4}`): what holds values takes it and gives it to them.
        if (stages != null)
        {
            EmitFormatSpec(stages, 0);
            switch (type)
            {
                case ArrayType { Rank: 1 } array:
                    EmitFormatterCall(runtime.FormatterFormatArraySpec, array.ElementType);
                break;

                case GenericInstanceType slice when runtime.FormatterSpecMethods.TryGetValue(slice.ElementType.FullName, out var format):
                    EmitFormatterCall(format, slice.GenericArguments[0]);
                break;

                default:
                    EmitFormatterCall(runtime.FormatterFormatValueSpec, type);
                break;
            }

            _il.Emit(OpCodes.Call, Library(InterpolationHandler, "AppendFormatted", "System.String"));
            return;
        }

        switch (type)
        {
            case { FullName: "System.String" }:
                break;

            case { FullName: "System.Boolean" }:
                _il.Emit(OpCodes.Call, _target.ImportReference(runtime.FormatterFormatBool));
                break;

            case GenericInstanceType { ElementType.FullName: "System.Nullable`1" } nullable
                when nullable.GenericArguments[0].FullName == "System.Boolean":
                _il.Emit(OpCodes.Call, _target.ImportReference(runtime.FormatterFormatNullableBool));
                break;

            case ArrayType { Rank: 1 } array:
                EmitFormatterCall(runtime.FormatterFormatArray, array.ElementType);
                break;

            case GenericInstanceType slice when runtime.FormatterMethods.TryGetValue(slice.ElementType.FullName, out var format):
                EmitFormatterCall(format, slice.GenericArguments[0]);
                break;

            // `T` may be anything, a `bool` included: it is decided when the program runs.
            case GenericParameter:
                EmitFormatterCall(runtime.FormatterFormatValue, type);
                break;

            // What implements `Formattable` is written by its `format`, not by the `ToString` of .NET (that gives the name of the type).
            case not null when ImplementsFormattable(type, runtime):
                if (type.IsValueType) _il.Emit(OpCodes.Box, type);
                _il.Emit(OpCodes.Call, _target.ImportReference(runtime.FormatterFormatFormattable));
                break;

            case { IsValueType: true }:
                _il.Emit(OpCodes.Call, _owner.GenericMethodOf(InterpolationHandler, "AppendFormatted", 1, type)!);
                return;

            // A reference: it may be an array or a boxed `bool`.
            default:
                _il.Emit(OpCodes.Call, _target.ImportReference(runtime.FormatterFormatObject));
                break;
        }

        _il.Emit(OpCodes.Call, Library(InterpolationHandler, "AppendFormatted", "System.String"));
    }

    /// <summary>The `FormatSpec` of the stage `index` of a format, with the next stages as the format of its items.</summary>
    private void EmitFormatSpec(IrFormatStage[] stages, int index)
    {
        var runtime = _owner.Backend.Runtime;
        var stage = stages[index];

        if (index + 1 < stages.Length)
        {
            EmitFormatSpecStage(stage);
            EmitFormatSpec(stages, index + 1);
            _il.Emit(OpCodes.Call, _target.ImportReference(runtime.FormatSpecWithItems));
        }
        else EmitFormatSpecStage(stage);
    }

    private void EmitFormatSpecStage(IrFormatStage stage)
    {
        _il.Emit(stage.Fancy ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
        if (stage.Presentation != null) _il.Emit(OpCodes.Ldstr, stage.Presentation); else _il.Emit(OpCodes.Ldnull);
        _il.Emit(OpCodes.Ldc_I4, stage.Alignment);
        _il.Emit(OpCodes.Ldc_I4, stage.Width);
        _il.Emit(OpCodes.Ldc_I4, stage.Fill);
        _il.Emit(OpCodes.Ldc_I4, stage.Precision);
        _il.Emit(stage.ShowSign ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
        _il.Emit(OpCodes.Call, _target.ImportReference(_owner.Backend.Runtime.FormatSpecMake));
    }

    /// <summary>If the type is, or implements, the protocol `Formattable` (the parameter of `Format` of the formatter).</summary>
    private static bool ImplementsFormattable(TypeReference type, TqRuntimeAssembly runtime)
    {
        var protocol = runtime.FormatterFormatFormattable.Parameters[0].ParameterType.FullName;
        if (type is GenericInstanceType or ArrayType or ByReferenceType or GenericParameter) return false;
        return type.FullName == protocol || (type.Resolve() is { } definition && definition.Interfaces.Any(@interface => @interface.InterfaceType.FullName == protocol));
    }

    private void EmitFormatterCall(MethodDefinition definition, TypeReference argument)
    {
        var method = new GenericInstanceMethod(_target.ImportReference(definition));
        method.GenericArguments.Add(argument);
        _il.Emit(OpCodes.Call, method);
    }

    /// <summary>
    /// `match`: the value is kept in a variable, each arm tests its conditions and jumps to its body, and `default` (wherever it is
    /// written) is the one that runs when none fits. As a value, the result is kept in a variable too, so the stack is the same wherever the arms end.
    /// </summary>
    private TypeReference? EmitMatch(IrMatch match, TypeReference? expected, bool discard)
    {
        if (match.SubjectLocal == null || match.Arms.Any(arm => !arm.IsDefault && arm.Conditions == null))
        {
            Report("This match was not checked", match.Location);
            return null;
        }

        TypeReference? resultType = null;
        VariableDefinition? result = null;
        if (!discard)
        {
            resultType = expected ?? (_types.Get(match) is { } known ? _owner.MapType(known, match.Location) : null);
            if (resultType == null)
            {
                Report("The arms of this 'match' do not have a type in common, so it cannot be used as a value", match.Location);
                return null;
            }

            result = NewTemp(resultType);
        }

        // The subject that is a type (`match T`) is not kept: the tests compare with it.
        var typeSubject = match.Arms.Any(arm => arm.Conditions?.OfType<IrTypeTest>().Any(test => test.SameType) == true);
        VariableDefinition? subject = null;
        if (!typeSubject)
        {
            subject = GetLocal(match.SubjectLocal);
            _boxedLocals.Remove(match.SubjectLocal);
            EmitValue(match.Subject, subject.VariableType);
            _il.Emit(OpCodes.Stloc, subject);
        }

        var end = _il.Create(OpCodes.Nop);
        var labels = match.Arms.Select(_ => _il.Create(OpCodes.Nop)).ToArray();

        for (var i = 0; i < match.Arms.Length; i++)
        {
            foreach (var condition in match.Arms[i].Conditions ?? [])
            {
                EmitValue(condition, Core("System.Boolean"));
                _il.Emit(OpCodes.Brtrue, labels[i]);
            }
        }

        // Without `default` the arms cover every value (the checker saw to it), so the last one is where nothing else fits.
        var fallback = Array.FindIndex(match.Arms, arm => arm.IsDefault);
        if (fallback < 0) fallback = match.Arms.Length - 1;
        _il.Emit(OpCodes.Br, fallback >= 0 ? labels[fallback] : end);

        for (var i = 0; i < match.Arms.Length; i++)
        {
            // Right after the `}` of an arm that is a block the label is hidden: the jump to it is not a stop of that `}`.
            if (i > 0 && match.Arms[i - 1].Body is IrBody) AppendJoin(labels[i]);
            else _il.Append(labels[i]);

            // `case Foo f`: `f` is the value as a `Foo`.
            if (match.Arms[i].Binding is { } binding && subject != null)
            {
                var named = GetLocal(binding);
                _boxedLocals.Remove(binding);
                _il.Emit(OpCodes.Ldloc, subject);
                if (subject.VariableType.IsValueType || subject.VariableType is GenericParameter) _il.Emit(OpCodes.Box, subject.VariableType);
                _il.Emit(OpCodes.Unbox_Any, named.VariableType);
                _il.Emit(OpCodes.Stloc, named);
            }

            switch (match.Arms[i].Body)
            {
                // In a `match` that is a value, `break <value>` gives it and leaves the block (as in a `catch`).
                case IrBody block when result != null:
                    _catches.Push(new CatchTarget(end, result, _breakTargets.Count, _protected));
                    EmitStatement(block);
                    _catches.Pop();
                break;

                case IrBody block:
                    EmitStatement(block); break;

                case IrExpression value when discard:
                    EmitDiscard(value); break;

                case IrExpression value:
                    EmitValue(value, resultType);
                    _il.Emit(OpCodes.Stloc, result!);
                break;
            }

            _il.Emit(OpCodes.Br, end);
        }

        if (match.EndLocation is { } closing)
        {
            _il.Append(end);
            MarkEndOfBlockAt(end, closing);
        }
        else if (match.Arms.Length > 0 && match.Arms[^1].Body is IrBody) AppendJoin(end);
        else _il.Append(end);
        if (result == null) return null;

        _il.Emit(OpCodes.Ldloc, result);
        return resultType;
    }

    /// <summary>
    /// A pattern that is a type: whether the value is one (`isinst`; a value type is boxed first), or, when the subject of the match
    /// is a type too, whether both are the same (`typeof(T) == typeof(X)`: a type is never kept as a value).
    /// </summary>
    private TypeReference EmitTypeTest(IrTypeTest test)
    {
        var wanted = _owner.MapExpression(test.Type);

        if (test.SameType)
        {
            EmitTypeOf(_owner.MapExpression(test.Value));
            EmitTypeOf(wanted);
            _il.Emit(OpCodes.Call, Library("System.Type", "op_Equality", "System.Type", "System.Type"));
            return Core("System.Boolean");
        }

        var actual = EmitValue(test.Value, null);
        if (actual.IsValueType || actual is GenericParameter) _il.Emit(OpCodes.Box, actual);

        if (test.Binding is not { } binding)
        {
            _il.Emit(OpCodes.Isinst, wanted);
            _il.Emit(OpCodes.Ldnull);
            _il.Emit(OpCodes.Cgt_Un);
            return Core("System.Boolean");
        }

        // `value is Foo f`: `f` is the value as a `Foo` when it is one, and the default of `Foo` when it is not.
        var named = GetLocal(binding);
        _boxedLocals.Remove(binding);
        var held = new VariableDefinition(Core("System.Object"));
        _il.Body.Variables.Add(held);
        var no = _il.Create(OpCodes.Nop);
        var end = _il.Create(OpCodes.Nop);

        _il.Emit(OpCodes.Stloc, held);
        _il.Emit(OpCodes.Ldloc, held);
        _il.Emit(OpCodes.Isinst, wanted);
        _il.Emit(OpCodes.Brfalse, no);
        _il.Emit(OpCodes.Ldloc, held);
        _il.Emit(OpCodes.Unbox_Any, named.VariableType);
        _il.Emit(OpCodes.Stloc, named);
        _il.Emit(OpCodes.Ldc_I4_1);
        _il.Emit(OpCodes.Br, end);
        _il.Append(no);
        _il.Emit(OpCodes.Ldloca, named);
        _il.Emit(OpCodes.Initobj, named.VariableType);
        _il.Emit(OpCodes.Ldc_I4_0);
        _il.Append(end);
        return Core("System.Boolean");
    }

    private void EmitTypeOf(TypeReference type)
    {
        _il.Emit(OpCodes.Ldtoken, type);
        _il.Emit(OpCodes.Call, Library("System.Type", "GetTypeFromHandle", "System.RuntimeTypeHandle"));
    }

    /// <summary>`&array`: the slice that refers to the array.</summary>
    private TypeReference? EmitAddressOf(IrAddressOf addressOf)
    {
        // `&x` of a variable that is a struct of a hierarchy: the object that has it, as a reference to the struct.
        if (addressOf.Operand is IrReference { Reference: LocalReference named } && BoxOf(named.Local) is { } box)
        {
            var value = GetLocal(named.Local);
            _il.Emit(OpCodes.Ldloc, box);
            return _owner.NestedOf(_owner.Backend.RefInterfaces[ModuleEmitter.RefKey(value.VariableType)], value.VariableType);
        }

        // `&x` of a variable or parameter: its address, a managed pointer. It is what a `ref` or `out` parameter of .NET takes
        // (`dictionary.TryGetValue(key, &value)`), whether the variable has a value (`i32`, a struct) or a reference (`*Object`, `string`:
        // `bag.TryGetValue(key, &object)`). An array is not that: `&array` is the slice of it.
        if (addressOf.Operand is IrReference { Reference: LocalReference or ParameterReference or IrField { Field: TqField } }
            && _types.Get(addressOf.Operand) is not (ArrayTypeRef or SliceTypeRef)
            && TypeOfNode(addressOf.Operand) is { } variableType and not (ArrayType or ByReferenceType))
        {
            EmitAddress(addressOf.Operand);
            return new ByReferenceType(variableType);
        }

        // `&array[i]`: where the array has the item, a managed pointer (a `Box` cannot point to it: the array can be moved).
        if (addressOf.Operand is IrIndex { Indices.Length: 1 } && _types.Get(addressOf.Operand) is StructTypeReference
            && TypeOfNode(addressOf.Operand) is { } itemType and not (ArrayType or ByReferenceType))
        {
            EmitAddress(addressOf.Operand);
            return new ByReferenceType(itemType);
        }

        // `&object.field`: where the object has the field, a managed pointer (a `Box` cannot point to it for the same reason).
        if (addressOf.Operand is IrAccess { access.Reference: IrField { Field: TqField } } && _types.Get(addressOf.Operand) is StructTypeReference
            && TypeOfNode(addressOf.Operand) is { } fieldType and not (ArrayType or ByReferenceType))
        {
            EmitAddress(addressOf.Operand);
            return new ByReferenceType(fieldType);
        }

        var actual = Emit(addressOf.Operand, null);

        // The array of a block of the stack already is a slice.
        if (IsSlice(actual, out _)) return actual;

        if (actual is not ArrayType array)
        {
            if (actual != null)
            {
                Report(
                    "'&' takes an array, or a variable of a struct"
                    + " that extends or is extended by another one (by value)",
                    addressOf.Location
                );
            }
            return actual;
        }

        var slice = _owner.SliceOf(array.ElementType);
        EmitSliceOfArray(slice);
        return slice;
    }

    private TypeReference? EmitArray(IrArray array)
    {
        if (_types.Get(array) is not ArrayTypeRef slice)
        {
            Report("The type of the elements of this array is not known", array.Location);
            return null;
        }

        var element = _owner.MapType(slice.Element, array.Location);

        _il.Emit(OpCodes.Ldc_I4, array.Elements.Length);
        _il.Emit(OpCodes.Newarr, element);

        for (var i = 0; i < array.Elements.Length; i++)
        {
            _il.Emit(OpCodes.Dup);
            _il.Emit(OpCodes.Ldc_I4, i);
            EmitValue(array.Elements[i], element);
            _il.Emit(OpCodes.Stelem_Any, element);
        }

        return new ArrayType(element);
    }

    private TypeReference? EmitIndex(IrIndex index)
    {
        if (index.Indices.Length != 1)
        {
            Report("Only one index is supported", index.Location);
            return null;
        }

        // An element read from memory that is known (a block) or from a slice that is a variable: its address, without making or copying a slice.
        if (!IsSlicing(index))
        {
            if (StackBlockOf(index.Target) is { } memory)
            {
                EmitBlockElement(memory, () => EmitValue(index.Indices[0], Core("System.Int32")));
                _il.Emit(OpCodes.Ldobj, memory.Element);
                return memory.Element;
            }

            if (_types.Get(index.Target) is SliceTypeRef elementOf)
            {
                var sliceOf = _owner.SliceOf(_owner.MapType(elementOf.Element, index.Location));
                EmitSliceElement(index.Target, sliceOf, () => EmitValue(index.Indices[0], Core("System.Int32")));
                _il.Emit(OpCodes.Ldobj, sliceOf.GenericArguments[0]);
                return sliceOf.GenericArguments[0];
            }
        }

        var target = Emit(index.Target, null);
        if (IsInlineArray(target, out var inlineTarget)) target = EmitInlineArrayView(target!, inlineTarget);

        if (target != null && IsSlicing(index))
            return EmitSliceOf(target, index.Indices[0]);

        if (target is ArrayType array)
        {
            EmitValue(index.Indices[0], Core("System.Int32"));
            _il.Emit(OpCodes.Ldelem_Any, array.ElementType);
            return array.ElementType;
        }

        if (IsSlice(target, out var slice))
        {
            var element = slice.GenericArguments[0];
            EmitElementAddress(slice, () => EmitValue(index.Indices[0], Core("System.Int32")));
            _il.Emit(OpCodes.Ldobj, element);
            return element;
        }

        Report("This value cannot be indexed", index.Location);
        return null;
    }

    // ---- Names

    private TypeReference? EmitReference(IrReference reference)
    {
        switch (reference.Reference)
        {
            case LocalReference local:
            {
                var variable = GetLocal(local.Local);
                if (_stackLocals.TryGetValue(local.Local, out var block)) return EmitBlockSlice(block);

                _il.Emit(OpCodes.Ldloc, variable);
                return variable.VariableType;
            }

            case ParameterReference { Parameter: var typeParameter } when GenericParameterTypeRef.IsTypeParameter(typeParameter):
                Report(
                    $"'{typeParameter.Name}' is a type: it exists only while compiling,"
                    + " and as a value it has no .NET equivalent",
                    reference.Location
                );
                return null;

            case ParameterReference parameter:
            {
                var definition = ParameterOf(parameter.Parameter);
                if (ParameterBlockOf(definition) is { } parameterBlock) return EmitBlockSlice(parameterBlock);
                _il.Emit(OpCodes.Ldarg, definition);

                // `*T` of a value: the value itself is wanted.
                if (definition.ParameterType is not ByReferenceType reference2) return definition.ParameterType;
                _il.Emit(OpCodes.Ldobj, reference2.ElementType);
                return reference2.ElementType;
            }

            case ThisReference:
                _il.Emit(OpCodes.Ldarg_0);
                if (_method.DeclaringType.IsValueType) _il.Emit(OpCodes.Ldobj, _method.DeclaringType);
                return _method.DeclaringType;

            case IrField field:
                return LoadField(field.Field, null, reference.Location);

            case BackingFieldReference backing:
                return LoadField(backing.Property, null, reference.Location);

            default:
                Report($"'{reference.Reference}' cannot be used as a value in .NET yet", reference.Location);
                return null;
        }
    }

    private TypeReference? EmitAccess(IrAccess access)
    {
        switch (access.access.Reference)
        {
            case IrField field:
                return LoadField(field.Field, access.baseExpr, access.Location);

            case BackingFieldReference backing:
                return LoadField(backing.Property, null, access.Location);

            // `slice.len`: the length of the array, as an `int`.
            case UnsolvedRef { Value: "len" } when _types.Get(access.baseExpr) is SliceTypeRef or ArrayTypeRef:
            {
                // The length of an array is in its type; that of a slice that is a variable is read from the variable.
                if (KnownLengthOf(access.baseExpr) is { } known)
                {
                    _il.Emit(OpCodes.Ldc_I4, known);
                    return Core("System.Int32");
                }

                if (_types.Get(access.baseExpr) is SliceTypeRef lengthOf)
                {
                    var sliceOf = _owner.SliceOf(_owner.MapType(lengthOf.Element, access.Location));
                    EmitSliceAddress(access.baseExpr, sliceOf);
                    _il.Emit(OpCodes.Ldfld, _owner.SliceLength(sliceOf));
                    return Core("System.Int32");
                }

                return EmitLength(EmitValue(access.baseExpr, null));
            }

            default:
                Report($"'{access.access.Reference}' cannot be used as a value in .NET yet", access.Location);
                return null;
        }
    }

    /// <summary>
    /// A field, a constant or a property of .NET. `baseExpr` is the value it is read from; without one it is a name
    /// of the struct the code is in (or of the namespace), so an instance field is of `this`.
    /// </summary>
    private TypeReference? LoadField(object member, IrExpression? baseExpr, SourceLocation location)
    {
        switch (member)
        {
            case TqNamedCase named when _owner.Backend.Definitions.TryGetValue(named, out var caseDefinition) && caseDefinition is FieldDefinition caseField:
                EmitConstant(caseField.Constant, location);
                return caseField.DeclaringType;

            case TqField field when _owner.Backend.Definitions.TryGetValue(field, out var definition) && definition is FieldDefinition fieldDefinition:
                if (fieldDefinition.HasConstant)
                {
                    EmitConstant(fieldDefinition.Constant, location);
                    return fieldDefinition.FieldType;
                }

                // The memory of an `[InlineArray]` field is not copied out of it: what is read is a slice over it.
                if (IsInlineArray(fieldDefinition.FieldType, out _) && FieldBlockOf(field, baseExpr) is { } fieldBlock) return EmitBlockSlice(fieldBlock);

                if (fieldDefinition.IsStatic)
                {
                    // The one of a generic struct is the one of the type with its arguments.
                    var staticHost = TqHost(null, fieldDefinition.DeclaringType);
                    _il.Emit(OpCodes.Ldsfld, staticHost != null ? OnHost(_owner.Use(fieldDefinition), staticHost) : _owner.Use(fieldDefinition));
                    return staticHost != null ? Instantiate(fieldDefinition.FieldType, [], staticHost.GenericArguments) : fieldDefinition.FieldType;
                }

                EmitFieldReceiver(baseExpr, fieldDefinition.DeclaringType);

                // A field of a generic struct is read through the type with its arguments.
                var tqHost = TqHost(baseExpr, fieldDefinition.DeclaringType);
                _il.Emit(OpCodes.Ldfld, tqHost != null ? OnHost(_owner.Use(fieldDefinition), tqHost) : _owner.Use(fieldDefinition));
                return tqHost != null ? Instantiate(fieldDefinition.FieldType, [], tqHost.GenericArguments) : fieldDefinition.FieldType;

            case TqProperty property when _owner.Backend.BackingFields.TryGetValue(property, out var backing):
                if (backing.IsStatic)
                {
                    _il.Emit(OpCodes.Ldsfld, _owner.Use(backing));
                    return backing.FieldType;
                }

                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(OpCodes.Ldfld, _owner.Use(backing));
                return backing.FieldType;

            case IntrinsicProperty intrinsic when baseExpr != null:
                return EmitIntrinsic(intrinsic.Owner.Name, intrinsic.Name, baseExpr, location);

            case DotnetField dotnetField:
            {
                var reference = _owner.Module.ImportReference(dotnetField.Reference);

                // A field of `List(i8)` is read through that type, with its own type in terms of `i8`.
                var host = dotnetField.IsStatic ? null : HostOf(baseExpr);
                if (host != null) reference = OnHost(reference, host);

                if (dotnetField.IsConstant)
                {
                    EmitConstant(dotnetField.Constant, location);
                }
                else if (dotnetField.IsStatic)
                {
                    _il.Emit(OpCodes.Ldsfld, reference);
                }
                else
                {
                    EmitFieldReceiver(baseExpr, reference.DeclaringType);
                    _il.Emit(OpCodes.Ldfld, reference);
                }

                return Instantiate(reference.FieldType, [], host?.GenericArguments);
            }

            case DotnetProperty { Getter: { } getter }:
            {
                var reference = _owner.Module.ImportReference(getter);
                var host = reference.HasThis ? HostOf(baseExpr, reference.DeclaringType) : null;
                if (host != null) reference = OnHost(reference, host);

                if (reference.HasThis) EmitFieldReceiver(baseExpr, reference.DeclaringType);
                _il.Emit(reference.HasThis && !reference.DeclaringType.IsValueType ? OpCodes.Callvirt : OpCodes.Call, reference);
                return Instantiate(reference.ReturnType, [], host?.GenericArguments);
            }

            default:
                Report($"The member '{(member as IMember)?.Name ?? member.ToString()}' cannot be read in .NET yet", location);
                return null;
        }
    }

    /// <summary>What a member of an instance is read from: the value before the dot, or `this`.</summary>
    private void EmitFieldReceiver(IrExpression? baseExpr, TypeReference declaring)
    {
        if (baseExpr == null)
        {
            // `this`; what a struct inherits is reached through its `__base`.
            _il.Emit(OpCodes.Ldarg_0);
            if (declaring.IsValueType) EmitBasePath(_method.DeclaringType, declaring);
        }
        else
        {
            EmitReceiver(baseExpr, declaring);
        }
    }

    /// <summary>
    /// With the address of a struct on the stack, the address of the struct it extends that is `to`: through `__base`,
    /// as many times as it takes. Nothing if `to` is not above it.
    /// </summary>
    private void EmitBasePath(TypeReference from, TypeReference to)
    {
        if (from is ByReferenceType reference) from = reference.ElementType;

        var current = from.FullName;
        while (current != to.FullName && _owner.Backend.BaseFields.TryGetValue(current, out var field))
        {
            _il.Emit(OpCodes.Ldflda, _owner.Use(field));
            current = field.FieldType.FullName;
        }
    }

    private bool IsRefInterface(TypeReference? type) => type != null && _owner.Backend.RefInterfaceNames.Contains(ModuleEmitter.RefKey(type));

    /// <summary>
    /// The variable (a struct by value) that a chain of `[TqReturnsSelf]` calls is made on, if the expression is such a chain
    /// (`x.write("a").write("b")` is the chain `x.write("a")` on `x`); null for anything else. `x` may be any place or value.
    /// </summary>
    private IrExpression? SelfChainRoot(IrExpression? expression)
    {
        var peeled = false;
        while (expression is IrCall { callee: IrAccess { baseExpr: var inner, access.Reference: FunctionTypeReference { Function: DotnetMethod { Role: MethodRole.ReturnsSelf, IsStatic: false } } } })
        {
            expression = inner;
            peeled = true;
        }

        // A struct by value, whatever it is in: a variable, a field, an element, a value that a call gave.
        return peeled && expression != null && TypeOfNode(expression) is { IsValueType: true } and not ByReferenceType and not GenericParameter && !IsRefInterface(TypeOfNode(expression))
            ? expression
            : null;
    }

    /// <summary>A value type is called and read through its address; a class through the reference.</summary>
    private void EmitReceiver(IrExpression receiver, TypeReference declaring)
    {
        if (!declaring.IsValueType)
        {
            // A value that calls what it inherits from `System.Object` or `ValueType` is boxed first.
            var received = EmitValue(receiver, null);
            if (received.IsValueType || received is GenericParameter) _il.Emit(OpCodes.Box, received);
            return;
        }

        // `x.write("a").write("b")` on a variable: the calls of the chain are made on the variable itself, so what the previous one gives
        // back is not needed as a reference (it would need the `Box` of the variable).
        if (SelfChainRoot(receiver) is { } root)
        {
            // What the chain is made on is evaluated once (a field of something that is a call, an element): its address is kept, and
            // every call of the chain takes it from there. A variable is the same wherever it is read.
            VariableDefinition? pinned = null;
            if (root is not IrReference { Reference: LocalReference or ParameterReference or ThisReference } && !_pinnedAddresses.ContainsKey(root))
            {
                EmitAddress(root);
                pinned = NewTemp(new ByReferenceType(TypeOfNode(root)!));
                _il.Emit(OpCodes.Stloc, pinned);
                _pinnedAddresses[root] = pinned;
            }

            EmitDiscard(receiver);
            EmitAddress(root);
            if (TypeOfNode(root) is { } rootType) EmitBasePath(rootType, declaring);
            if (pinned != null) _pinnedAddresses.Remove(root);
            return;
        }

        var actual = TypeOfNode(receiver);

        // A reference to a struct of a hierarchy: its value is read through the interface, which has it.
        if (IsRefInterface(actual) && _owner.Backend.RefGetters.TryGetValue(ModuleEmitter.RefKey(declaring), out var getter))
        {
            EmitValue(receiver, null);
            _il.Emit(OpCodes.Callvirt, _owner.MemberOf(getter, _owner.NestedOf(_owner.Backend.RefInterfaces[ModuleEmitter.RefKey(declaring)], declaring)));
            return;
        }

        EmitAddress(receiver);
        if (actual != null) EmitBasePath(actual, declaring);
    }

    /// <summary>
    /// The receiver of a call that gives back the reference it was made on (`[TqReturnsSelf]`): as <see cref="EmitFieldReceiver"/> leaves it
    /// on the stack, and the local that holds the reference that the call gives (the `Box` of a variable, the reference it was called through,
    /// or the class). Null if the receiver cannot be kept: it was reported.
    /// </summary>
    private (VariableDefinition Held, TypeReference Type)? EmitSelfReceiver(IrExpression receiver, TypeReference declaring, SourceLocation location)
    {
        // The calls before are made on the variable; what is kept is its reference.
        if (SelfChainRoot(receiver) is { } chainRoot)
        {
            EmitDiscard(receiver);
            receiver = chainRoot;
        }

        var actual = TypeOfNode(receiver);

        if (declaring.IsValueType)
        {
            // A struct of a hierarchy is a reference (`Ref`) that is not an address: it is kept as it is, and its value is read from it.
            if (IsRefInterface(actual) && _owner.Backend.RefGetters.TryGetValue(ModuleEmitter.RefKey(declaring), out var getter))
            {
                var held = NewTemp(actual!);
                EmitValue(receiver, null);
                _il.Emit(OpCodes.Dup);
                _il.Emit(OpCodes.Stloc, held);
                _il.Emit(OpCodes.Callvirt, _owner.MemberOf(getter, _owner.NestedOf(_owner.Backend.RefInterfaces[ModuleEmitter.RefKey(declaring)], declaring)));
                return (held, actual!);
            }

            // A variable that is a struct has its `Box`, which is what `&x` is: the reference that the call gives back.
            if (receiver is IrReference { Reference: LocalReference local } && BoxOf(local.Local) is { } box)
            {
                EmitFieldReceiver(receiver, declaring);
                return (box, _owner.NestedOf(_owner.Backend.RefInterfaces[ModuleEmitter.RefKey(declaring)], declaring));
            }

            Report($"A method that returns its own reference cannot be called on this '{declaring.Name}': call it on a variable or through a reference", location);
            EmitFieldReceiver(receiver, declaring);
            return null;
        }

        EmitFieldReceiver(receiver, declaring);
        var reference = NewTemp(declaring);
        _il.Emit(OpCodes.Dup);
        _il.Emit(OpCodes.Stloc, reference);
        return (reference, declaring);
    }

    /// <summary>The address of a value, for what takes a `this` that is a struct. Whatever has none is copied first.</summary>
    private void EmitAddress(IrExpression expression)
    {
        if (_pinnedAddresses.TryGetValue(expression, out var pinned))
        {
            _il.Emit(OpCodes.Ldloc, pinned);
            return;
        }

        switch (expression)
        {
            case IrReference { Reference: LocalReference local }:
                // A local that is a reference (`*S` of a struct that is not in a hierarchy: a managed pointer) already is the address.
                _il.Emit(GetLocal(local.Local).VariableType is ByReferenceType ? OpCodes.Ldloc : OpCodes.Ldloca, GetLocal(local.Local));
                return;

            case IrReference { Reference: ParameterReference parameter }:
            {
                var definition = ParameterOf(parameter.Parameter);
                _il.Emit(definition.ParameterType is ByReferenceType ? OpCodes.Ldarg : OpCodes.Ldarga, definition);
                return;
            }

            // A field of a namespace: the address of the static field.
            case IrReference { Reference: IrField { Field: TqField global } }
                when _owner.Backend.Definitions.TryGetValue(global, out var globalDefinition)
                     && globalDefinition is FieldDefinition { HasConstant: false, IsStatic: true } globalField:
            {
                var host = TqHost(null, globalField.DeclaringType);
                _il.Emit(OpCodes.Ldsflda, host != null ? OnHost(_owner.Use(globalField), host) : _owner.Use(globalField));
                return;
            }

            // The `this` of a struct is already an address.
            case IrReference { Reference: ThisReference }:
                _il.Emit(OpCodes.Ldarg_0);
                return;

            case IrAccess { access.Reference: IrField { Field: TqField field } } access
                when _owner.Backend.Definitions.TryGetValue(field, out var definition) && definition is FieldDefinition { HasConstant: false } fieldDefinition:
                if (fieldDefinition.IsStatic)
                {
                    var staticHost = TqHost(null, fieldDefinition.DeclaringType);
                    _il.Emit(OpCodes.Ldsflda, staticHost != null ? OnHost(_owner.Use(fieldDefinition), staticHost) : _owner.Use(fieldDefinition));
                }
                else
                {
                    EmitReceiver(access.baseExpr, fieldDefinition.DeclaringType);
                    var addressHost = TqHost(access.baseExpr, fieldDefinition.DeclaringType);
                    _il.Emit(OpCodes.Ldflda, addressHost != null ? OnHost(_owner.Use(fieldDefinition), addressHost) : _owner.Use(fieldDefinition));
                }
                return;
        }

        // An element of an array, a slice or a block of the stack: its own address, so that what is written through it stays in place.
        if (expression is IrIndex { Indices.Length: 1 } element && !IsSlicing(element) && TryEmitElementAddress(element)) return;

        var type = EmitValue(expression, null);
        var copy = NewTemp(type);
        _il.Emit(OpCodes.Stloc, copy);
        _il.Emit(OpCodes.Ldloca, copy);
    }

    private bool TryEmitElementAddress(IrIndex index)
    {
        if (StackBlockOf(index.Target) is { } block)
        {
            EmitBlockElement(block, () => EmitValue(index.Indices[0], Core("System.Int32")));
            return true;
        }

        switch (_types.Get(index.Target))
        {
            case SliceTypeRef sliceType:
            {
                var slice = _owner.SliceOf(_owner.MapType(sliceType.Element, index.Location));
                EmitSliceElement(index.Target, slice, () => EmitValue(index.Indices[0], Core("System.Int32")));
                return true;
            }

            case ArrayTypeRef arrayType:
            {
                var elementType = _owner.MapType(arrayType.Element, index.Location);
                EmitValue(index.Target, null);
                EmitValue(index.Indices[0], Core("System.Int32"));
                _il.Emit(OpCodes.Ldelema, elementType);
                return true;
            }
        }

        return false;
    }

    // ---- Calls

    private TypeReference? EmitCall(IrCall call, bool discard = false)
    {
        var reference = call.callee switch
        {
            IrReference named => named.Reference,
            IrAccess { access.Reference: var member } => member,
            _ => null,
        };
        var receiver = (call.callee as IrAccess)?.baseExpr;

        if (reference is not FunctionTypeReference { Function: var function })
        {
            var arguments = string.Join(", ", call.ArgumentsList.arguments.Select(Shape));

            var sb = new StringBuilder();
            sb.AppendLine("This call could not be resolved to a function:");
            sb.Append("The callee is ").Append(Shape(call.callee)).AppendLine(",");
            sb.Append("with the arguments ").Append(arguments).AppendLine(".");
            sb.Append("The type checker did not choose an overload for it (see --dump-ir)");

            Report(sb.ToString(), call.Location);
            return null;
        }

        switch (function)
        {
            case IntrinsicMethod intrinsic when receiver != null:
                return EmitIntrinsic(intrinsic.Owner.Name, intrinsic.Name, receiver, call.Location);



            case TqFunction tq when _owner.Backend.Definitions.TryGetValue(tq, out var definition) && definition is MethodDefinition method:
            {
                // Through a reference to a struct of a hierarchy the call goes to the interface, so that the most derived function runs.
                if (!method.IsStatic && receiver != null && method.DeclaringType.IsValueType && IsRefInterface(TypeOfNode(receiver)) && SelfChainRoot(receiver) == null
                    && _owner.Backend.RefMethods.TryGetValue(tq, out var interfaceMethod))
                {
                    EmitValue(receiver, null);
                    EmitArguments(call.ArgumentsList.arguments, method.Parameters, tq.Parameters);
                    var through = OutTemp(method, [], null);
                    _il.Emit(OpCodes.Callvirt, _owner.MemberOf(interfaceMethod, TypeOfNode(receiver)!));
                    if (through != null) _il.Emit(OpCodes.Ldloc, through);
                    return through?.VariableType ?? (IsVoid(method.ReturnType) ? null : method.ReturnType);
                }

                if (!method.IsStatic) EmitFieldReceiver(receiver, method.DeclaringType);

                // A function of a generic struct is called through the type with its arguments: its signature says `T`, the type says `u32`.
                var tqHost = method.IsStatic ? null : TqHost(receiver, method.DeclaringType);
                var typeArguments = EmitArguments(call.ArgumentsList.arguments, method.Parameters, tq.Parameters, tqHost?.GenericArguments);

                // The types a generic function is given are the type arguments of the method.
                var target = tqHost != null ? OnHost(_owner.Use(method), tqHost) : _owner.Use(method);
                var returned = Instantiate(method.ReturnType, [], tqHost?.GenericArguments);
                if (typeArguments.Count > 0)
                {
                    var instance = new GenericInstanceMethod(target);
                    foreach (var typeArgument in typeArguments) instance.GenericArguments.Add(MethodTypeArgument(typeArgument));
                    target   = instance;
                    returned = Instantiate(returned, typeArguments, tqHost?.GenericArguments);
                }

                var outValue = OutTemp(method, typeArguments, tqHost?.GenericArguments);
                var instanceOfClass = !method.IsStatic && !method.DeclaringType.IsValueType;
                _il.Emit(instanceOfClass ? OpCodes.Callvirt : OpCodes.Call, target);
                if (outValue != null)
                {
                    _il.Emit(OpCodes.Ldloc, outValue);
                    return outValue.VariableType;
                }
                return IsVoid(returned) ? null : returned;
            }

            case DotnetMethod dotnet:
            {
                var method = _owner.Module.ImportReference(dotnet.Reference);

                // A method of `List(i8)` is called through that type: its signature says `T`, the type says `i8`.
                var host = method.HasThis ? HostOf(receiver, method.DeclaringType) : null;
                if (host != null) method = OnHost(method, host);
                var hostArguments = host?.GenericArguments;

                // `[TqReturnsSelf]`: the reference the call is made on is what the call gives, so it is kept before the receiver is used.
                (VariableDefinition Held, TypeReference Type)? self = null;
                if (method.HasThis)
                {
                    if (dotnet.Role == MethodRole.ReturnsSelf && receiver != null && !discard) self = EmitSelfReceiver(receiver, method.DeclaringType, call.Location);
                    else EmitFieldReceiver(receiver, method.DeclaringType);
                }

                // The generic parameters of the method come first in the call, then its own parameters.
                TqParameter[]? declared = null;
                if (dotnet.TypeParameters.Count > 0)
                {
                    declared =
                    [
                        ..dotnet.TypeParameters,
                        ..method.Parameters.Select(parameter => new TqParameter(
                            new IrReference(default, new TypeMetaReference(CompilerStd.Types.AnyType)), parameter.Name)),
                    ];
                }

                // The result comes through the last parameter, an `out`: it is not an argument of the call in Tq.
                IList<ParameterDefinition> written = dotnet.ResultThroughOut ? method.Parameters.Take(method.Parameters.Count - 1).ToList() : method.Parameters;
                if (dotnet.ResultThroughOut && declared != null) declared = declared[..^1];
                var dotnetTypeArguments = EmitArguments(call.ArgumentsList.arguments, written, declared, hostArguments);
                VariableDefinition? through = null;
                if (dotnet.ResultThroughOut)
                {
                    var element = ((ByReferenceType)method.Parameters[^1].ParameterType).ElementType;
                    var resultType = Instantiate(Instantiate(element, [], hostArguments), dotnetTypeArguments, hostArguments);
                    through = NewTemp(resultType);
                    _il.Emit(OpCodes.Ldloca, through);
                }

                MethodReference dotnetTarget = method;
                var dotnetReturned = Instantiate(method.ReturnType, [], hostArguments);
                if (dotnetTypeArguments.Count > 0)
                {
                    var instance = new GenericInstanceMethod(method);
                    foreach (var typeArgument in dotnetTypeArguments) instance.GenericArguments.Add(MethodTypeArgument(typeArgument));
                    dotnetTarget   = instance;
                    dotnetReturned = Instantiate(method.ReturnType, dotnetTypeArguments, hostArguments);
                }

                _il.Emit(method.HasThis && !method.DeclaringType.IsValueType ? OpCodes.Callvirt : OpCodes.Call, dotnetTarget);
                if (self != null)
                {
                    // What the method returns is the protocol; what the call gives is the reference it was made on.
                    if (!IsVoid(dotnetReturned)) _il.Emit(OpCodes.Pop);
                    _il.Emit(OpCodes.Ldloc, self.Value.Held);
                    return self.Value.Type;
                }
                if (through != null) return EmitResultThroughOut(through);
                return IsVoid(dotnetReturned) ? null : dotnetReturned;
            }

            default:
                Report($"The function '{function.Name}' is not emitted, so it cannot be called", call.Location);
                return null;
        }
    }

    /// <summary>
    /// With the `bool` of a method that gives its result through `out` on the stack: the result as a nullable, which is the value
    /// when there is one and null (or an empty `Nullable&lt;T&gt;`) when there is not.
    /// </summary>
    private TypeReference EmitResultThroughOut(VariableDefinition held)
    {
        var empty = _il.Create(OpCodes.Nop);
        var end = _il.Create(OpCodes.Nop);

        _il.Emit(OpCodes.Brfalse, empty);
        _il.Emit(OpCodes.Ldloc, held);

        if (!held.VariableType.IsValueType)
        {
            _il.Emit(OpCodes.Br, end);
            _il.Append(empty);
            _il.Emit(OpCodes.Ldnull);
            _il.Append(end);
            return held.VariableType;
        }

        var nullable = new GenericInstanceType(Core("System.Nullable`1"));
        nullable.GenericArguments.Add(held.VariableType);
        var none = NewTemp(nullable);

        _il.Emit(OpCodes.Newobj, _owner.GenericMember("System.Nullable`1", nullable, ".ctor", 1));
        _il.Emit(OpCodes.Br, end);
        _il.Append(empty);
        _il.Emit(OpCodes.Ldloca, none);
        _il.Emit(OpCodes.Initobj, nullable);
        _il.Emit(OpCodes.Ldloc, none);
        _il.Append(end);
        return nullable;
    }

    /// <summary>
    /// For a method that gives its result through `out`: a local to receive it, whose address is put on the stack as the
    /// last argument. Null for any other method.
    /// </summary>
    private VariableDefinition? OutTemp(MethodDefinition method, List<TypeReference> typeArguments, IList<TypeReference>? hostArguments)
    {
        if (!_owner.Backend.OutResults.TryGetValue(method, out var result)) return null;

        var type = Instantiate(result, [], hostArguments);
        if (typeArguments.Count > 0) type = Instantiate(type, typeArguments, hostArguments);

        var value = NewTemp(type);
        _il.Emit(OpCodes.Ldloca, value);
        return value;
    }

    /// <summary>
    /// The arguments, each as its parameter wants it: a value converted to the type, or the address when it is a `*T` of a
    /// value. What the call leaves out is the default of the parameter. The arguments that are for `type` parameters
    /// emit nothing: they are the types the method is instantiated with, which are returned.
    /// </summary>
    private List<TypeReference> EmitArguments(
        IrExpression[] arguments,
        IList<ParameterDefinition> parameters,
        TqParameter[]? declared,
        IList<TypeReference>? hostArguments = null
    )
    {
        var types = new List<TypeReference>();

        // A Tq function lists the parameters of the type `type` too; .NET lists only the values.
        var count = declared?.Length ?? parameters.Count;
        var runtime = 0;

        for (var i = 0; i < count; i++)
        {
            var argument = i < arguments.Length ? arguments[i] : declared?[i].DefaultValue;

            if (declared != null && GenericParameterTypeRef.IsTypeParameter(declared[i]))
            {
                if (argument == null) Report($"The type '{declared[i].Name}' is missing", _function.SourceLocation);
                else types.Add(_owner.MapExpression(argument));
                continue;
            }

            // The types come first, so what the parameter says in terms of them is known here.
            var type = Instantiate(parameters[runtime].ParameterType, types, hostArguments);
            var name = parameters[runtime].Name;
            runtime++;

            if (argument == null)
            {
                Report($"The argument '{name}' is missing", _function.SourceLocation);
                continue;
            }

            // A `ref S` of a struct of Tq: the address of where the struct is. A reference to it (`S.Ref`) gives it through `Value`.
            if (type is ByReferenceType { ElementType: var pointee } && _owner.Backend.RefGetters.ContainsKey(ModuleEmitter.RefKey(pointee)))
            {
                EmitStructAddress(argument, pointee);
                continue;
            }

            // `&x` already is the address that a `ref` or `out` parameter takes; anything else is addressed (or copied first).
            if (type is ByReferenceType && argument is IrAddressOf) EmitValue(argument, null);
            // A value that already is a reference (`let reference = refFromPtr(...)`) is passed as it is, not as the address of its variable.
            else if (type is ByReferenceType && TypeOfNode(argument) is ByReferenceType) EmitValue(argument, type);
            else if (type is ByReferenceType) EmitAddress(argument);
            else EmitValue(argument, type);
        }

        return types;
    }

    /// <summary>The address of a struct of Tq (a `ref S`), from a `*S`, `&x`, a parameter that is a `ref` or a value (put in a temporary first).</summary>
    private void EmitStructAddress(IrExpression argument, TypeReference pointee)
    {
        if (argument is IrReference { Reference: ParameterReference parameter } && !GenericParameterTypeRef.IsTypeParameter(parameter.Parameter)
            && ParameterOf(parameter.Parameter).ParameterType is ByReferenceType)
        {
            _il.Emit(OpCodes.Ldarg, ParameterOf(parameter.Parameter));
            return;
        }

        if (argument is IrReference { Reference: LocalReference named } && GetLocal(named.Local).VariableType is ByReferenceType)
        {
            _il.Emit(OpCodes.Ldloc, GetLocal(named.Local));
            return;
        }

        var actual = Emit(argument, null);
        if (actual is ByReferenceType) return;

        if (IsRefInterface(actual))
        {
            _il.Emit(OpCodes.Callvirt, _owner.MemberOf(_owner.Backend.RefGetters[ModuleEmitter.RefKey(pointee)],
                _owner.NestedOf(_owner.Backend.RefInterfaces[ModuleEmitter.RefKey(pointee)], pointee)));
            return;
        }

        // A struct by value: a temporary has it for the call.
        var temp = NewTemp(actual ?? pointee);
        _il.Emit(OpCodes.Stloc, temp);
        _il.Emit(OpCodes.Ldloca, temp);
    }

    /// <summary>A type of the signature of a generic method, with the generic parameters replaced by the type arguments.</summary>
    /// <param name="typeArguments">The ones of the method (`!!0`).</param>
    /// <param name="hostArguments">The ones of the generic type the member is of (`!0`): `i8` in `List(i8)`.</param>
    private static TypeReference Instantiate(
        TypeReference type,
        IList<TypeReference> typeArguments,
        IList<TypeReference>? hostArguments = null
    )
    {
        switch (type)
        {
            case GenericParameter { Type: GenericParameterType.Method } generic when generic.Position < typeArguments.Count:
                return typeArguments[generic.Position];

            case GenericParameter { Type: GenericParameterType.Type } generic when hostArguments != null && generic.Position < hostArguments.Count:
                return hostArguments[generic.Position];

            case ArrayType array:
                return new ArrayType(Instantiate(array.ElementType, typeArguments, hostArguments));

            case ByReferenceType byRef:
                return new ByReferenceType(Instantiate(byRef.ElementType, typeArguments, hostArguments));

            case GenericInstanceType instance when instance.GenericArguments.Any(argument => argument.ContainsGenericParameter):
                var result = new GenericInstanceType(instance.ElementType);
                foreach (var argument in instance.GenericArguments)
                    result.GenericArguments.Add(Instantiate(argument, typeArguments, hostArguments));
                return result;

            default:
                return type;
        }
    }

    /// <summary>
    /// The generic type that a value is of, when it is one of .NET (`List(i8)`): what a member of it is called through.
    /// Null for anything else, and for no value.
    /// </summary>
    private GenericInstanceType? HostOf(IrExpression? value, TypeReference? declaring = null)
    {
        if (value == null || _types.Get(value) is not { } type) return null;
        if (CompilerStd.Types.IsRef(type, out var referred)) type = referred;

        return type is StructTypeReference { Struct: GenericInstance { Definition: DotnetClass or DotnetStruct or DotnetGenericInterface } }
            && _owner.MapType(type, value.Location) is GenericInstanceType host
            // A member the type inherits is called through the type that declares it (`MoveNext` is of `IEnumerator`, not of
            // `IEnumerator<T>`), so only a member declared by the generic type itself goes through it.
            && (declaring == null || host.ElementType.FullName == declaring.GetElementType().FullName)
                ? host
                : null;
    }

    /// <summary>
    /// The generic type of Tq that a member is of, with its arguments: the type of the value it is read from
    /// (`DynamicArray(u32)`), or, in the code of the struct itself (`this`), the struct with its own parameters. Null if the
    /// struct is not generic.
    /// </summary>
    private GenericInstanceType? TqHost(IrExpression? receiver, TypeReference declaring)
    {
        if (!declaring.HasGenericParameters) return null;

        if (receiver != null && _types.Get(receiver) is { } type)
        {
            if (CompilerStd.Types.IsRef(type, out var referred)) type = referred;
            if (_owner.MapType(type, receiver.Location) is GenericInstanceType host && host.ElementType.FullName == declaring.FullName)
                return host;
        }

        var self = new GenericInstanceType(declaring);
        foreach (var parameter in declaring.GenericParameters) self.GenericArguments.Add(parameter);
        return self;
    }

    /// <summary>The same method as a member of this instance of its generic type; the signature stays in terms of `!0`.</summary>
    internal static MethodReference OnHost(MethodReference method, GenericInstanceType host)
    {
        var rebased = new MethodReference(method.Name, method.ReturnType, host)
        {
            HasThis           = method.HasThis,
            ExplicitThis      = method.ExplicitThis,
            CallingConvention = method.CallingConvention,
        };

        foreach (var parameter in method.Parameters) rebased.Parameters.Add(new ParameterDefinition(parameter.ParameterType));
        foreach (var parameter in method.GenericParameters) rebased.GenericParameters.Add(new GenericParameter(parameter.Name, rebased));
        return rebased;
    }

    private static CecilField OnHost(CecilField field, GenericInstanceType host) => new(field.Name, field.FieldType, host);

    /// <summary>
    /// `allocator.create(T)` and `allocator.create(T)(...)`: the allocator is only evaluated, and the object is created here. A class without a constructor is
    /// an object with every field zero; with one, the `newobj` of it (the only way to call a constructor). A struct by value goes in its `Box`.
    /// </summary>
    private TypeReference? EmitAllocation(IrNew creation)
    {
        var allocatorType = EmitValue(creation.Allocator!, null);
        if (allocatorType != null && allocatorType.FullName != "System.Void") _il.Emit(OpCodes.Pop);

        var type = _owner.MapExpression(creation.Type!);

        if (type.IsValueType && !_owner.Backend.RefBoxes.ContainsKey(ModuleEmitter.RefKey(type)))
        {
            Report($"'{type.Name}' is a struct by value that has no reference to be created on the heap", creation.Location);
            return null;
        }

        if (creation.Uninitialized)
        {
            if (!type.IsValueType)
            {
                _il.Emit(OpCodes.Ldtoken, type);
                _il.Emit(OpCodes.Call, Library("System.Type", "GetTypeFromHandle", "System.RuntimeTypeHandle"));
                _il.Emit(OpCodes.Call, Library("System.Runtime.CompilerServices.RuntimeHelpers", "GetUninitializedObject", "System.Type"));
                _il.Emit(OpCodes.Castclass, type);
                return type;
            }

            var empty = _owner.Backend.RefBoxes[ModuleEmitter.RefKey(type)];
            var emptyBox = _owner.NestedOf(empty, type);
            _il.Emit(OpCodes.Newobj, _owner.MemberOf(empty.Methods.First(method => method.IsConstructor && !method.HasParameters), emptyBox));
            return _owner.NestedOf(_owner.Backend.RefInterfaces[ModuleEmitter.RefKey(type)], type);
        }

        var created = EmitNew(creation with { Allocator = null });
        if (created == null || !created.IsValueType) return created;

        var boxType = _owner.Backend.RefBoxes[ModuleEmitter.RefKey(created)];
        var box = _owner.NestedOf(boxType, created);
        _il.Emit(OpCodes.Newobj, _owner.MemberOf(boxType.Methods.First(method => method.IsConstructor && method.HasParameters), box));
        return _owner.NestedOf(_owner.Backend.RefInterfaces[ModuleEmitter.RefKey(created)], created);
    }

    private TypeReference? EmitNew(IrNew creation)
    {
        if (creation.Allocator != null) return EmitAllocation(creation);

        var type = _owner.MapExpression(creation.Type!);
        var arguments = creation.ArgumentsList.arguments;

        switch (creation.Constructor)
        {
            case TqFunction tq when _owner.Backend.Definitions.TryGetValue(tq, out var definition) && definition is MethodDefinition constructor:
                var createdHost = type as GenericInstanceType;
                EmitArguments(arguments, constructor.Parameters, tq.Parameters, createdHost?.GenericArguments);
                _il.Emit(OpCodes.Newobj, createdHost != null ? OnHost(_owner.Use(constructor), createdHost) : _owner.Use(constructor));
                return type;

            case DotnetMethod dotnet:
            {
                var constructor = _owner.Module.ImportReference(dotnet.Reference);
                var hostArguments = (type as GenericInstanceType)?.GenericArguments;
                if (type is GenericInstanceType host) constructor = OnHost(constructor, host);

                EmitArguments(arguments, constructor.Parameters, null, hostArguments);
                _il.Emit(OpCodes.Newobj, constructor);
                return type;
            }
        }

        // No constructor was chosen: a class without one has the one it was given, a struct is all zeros.
        var tqStruct = TypeExpressions.Raw(creation.Type!) switch
        {
            StructTypeReference { Struct: TqStruct direct } => direct,
            StructTypeReference { Struct: GenericInstance { Definition: TqStruct generic } } => generic,
            _ => null,
        };

        // A class has the constructor it was given; so has a struct by value that has initial values for its fields.
        if (tqStruct != null && _owner.Backend.DefaultConstructors.TryGetValue(tqStruct, out var defaultConstructor))
        {
            _il.Emit(OpCodes.Newobj, type is GenericInstanceType defaultHost
                ? OnHost(_owner.Use(defaultConstructor), defaultHost)
                : _owner.Use(defaultConstructor));
            return type;
        }

        if (type.IsValueType)
        {
            var value = NewTemp(type);
            _il.Emit(OpCodes.Ldloca, value);
            _il.Emit(OpCodes.Initobj, type);
            _il.Emit(OpCodes.Ldloc, value);
            return type;
        }

        Report($"There is no constructor to create '{type.Name}'", creation.Location);
        return null;
    }

    // ---- Operators

    private TypeReference? CommonType(IrExpression left, IrExpression right)
    {
        var leftType = _types.Get(left);
        var rightType = _types.Get(right);

        if (leftType == null || rightType == null)
        {
            Report($"The type of an operand is not known:{Environment.NewLine}"
                + $"the left one is {Shape(left)} and the right one is {Shape(right)}", left.Location);
            return null;
        }

        var leftLiteral = leftType is ComptimeIntegerTypeRef or ComptimeDecimalTypeRef;
        var rightLiteral = rightType is ComptimeIntegerTypeRef or ComptimeDecimalTypeRef;

        // A literal goes with the type of its partner; two literals are the default number.
        if (leftLiteral && rightLiteral)
            return Core(leftType is ComptimeDecimalTypeRef || rightType is ComptimeDecimalTypeRef ? "System.Double" : "System.Int32");
        if (leftLiteral) return _owner.MapType(rightType, right.Location);
        if (rightLiteral) return _owner.MapType(leftType, left.Location);

        var a = _owner.MapType(leftType, left.Location);
        var b = _owner.MapType(rightType, right.Location);
        if (a.FullName == b.FullName) return a;

        if (TryNum(a, out var numberA) && TryNum(b, out var numberB)) return Rank(numberA) >= Rank(numberB) ? a : b;
        return a;
    }

    private static bool IsNullableValue(TypeReference type, out GenericInstanceType nullable)
    {
        nullable = (type as GenericInstanceType)!;
        return type is GenericInstanceType { ElementType.FullName: "System.Nullable`1" };
    }

    /// <summary>`x == null` / `x != null`: a `Nullable<T>` has a value or not; a reference is null or not.</summary>
    private TypeReference EmitNullComparison(IrBinary binary)
    {
        var equal = binary.Operator == BinaryOperator.Equal;
        var other = binary.Left is IrNull ? binary.Right : binary.Left;

        if (other is IrNull)
        {
            _il.Emit(equal ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
            return Core("System.Boolean");
        }

        // A `?T` that is a variable is asked from the variable itself, which is not copied.
        if (other is IrReference { Reference: LocalReference or ParameterReference } && TypeOfNode(other) is { } heldType && IsNullableValue(heldType, out var held))
        {
            EmitAddress(other);
            _il.Emit(OpCodes.Call, _owner.GenericMember("System.Nullable`1", held, "get_HasValue", 0));
            if (equal)
            {
                _il.Emit(OpCodes.Ldc_I4_0);
                _il.Emit(OpCodes.Ceq);
            }

            return Core("System.Boolean");
        }

        var type = EmitValue(other, null);
        if (IsNullableValue(type, out var nullable))
        {
            var temp = NewTemp(type);
            _il.Emit(OpCodes.Stloc, temp);
            _il.Emit(OpCodes.Ldloca, temp);
            _il.Emit(OpCodes.Call, _owner.GenericMember("System.Nullable`1", nullable, "get_HasValue", 0));
            if (equal)
            {
                _il.Emit(OpCodes.Ldc_I4_0);
                _il.Emit(OpCodes.Ceq);
            }
        }
        else if (type is PointerType)
        {
            // An `UnsafePtr(T)` is null when it is the address 0.
            _il.Emit(OpCodes.Ldc_I4_0);
            _il.Emit(OpCodes.Conv_U);
            _il.Emit(OpCodes.Ceq);
            if (!equal)
            {
                _il.Emit(OpCodes.Ldc_I4_0);
                _il.Emit(OpCodes.Ceq);
            }
        }
        else
        {
            _il.Emit(OpCodes.Ldnull);
            _il.Emit(equal ? OpCodes.Ceq : OpCodes.Cgt_Un);
        }

        return Core("System.Boolean");
    }

    /// <summary>`a ?? b`: the value of `a` if it has one, `b` if not (which is only evaluated then).</summary>
    /// <summary>`a and b`, `a or b`: the right side runs only when the left does not decide.</summary>
    private TypeReference EmitLogical(IrLogical logical)
    {
        var decided = _il.Create(OpCodes.Nop);
        var end = _il.Create(OpCodes.Nop);

        EmitValue(logical.Left, Core("System.Boolean"));
        _il.Emit(logical.IsAnd ? OpCodes.Brfalse : OpCodes.Brtrue, decided);
        EmitValue(logical.Right, Core("System.Boolean"));
        _il.Emit(OpCodes.Br, end);
        _il.Append(decided);
        _il.Emit(logical.IsAnd ? OpCodes.Ldc_I4_0 : OpCodes.Ldc_I4_1);
        _il.Append(end);
        return Core("System.Boolean");
    }

    /// <summary>`c ? a : b`: only the branch that is chosen runs, and both leave a value of the same type on the stack.</summary>
    private TypeReference? EmitConditional(IrConditional conditional, TypeReference? expected)
    {
        var resultType = expected ?? (_types.Get(conditional) is { } known ? _owner.MapType(known, conditional.Location) : null);
        var otherwise = _il.Create(OpCodes.Nop);
        var end = _il.Create(OpCodes.Nop);

        EmitValue(conditional.Condition, Core("System.Boolean"));
        _il.Emit(OpCodes.Brfalse, otherwise);
        var thenType = EmitValue(conditional.Then, resultType);
        _il.Emit(OpCodes.Br, end);
        _il.Append(otherwise);
        EmitValue(conditional.Else, resultType ?? thenType);
        _il.Append(end);
        return resultType ?? thenType;
    }

    private TypeReference EmitCoalesce(IrBinary binary)
    {
        // A `?T` that is a variable is asked and read from the variable itself, which is not copied.
        if (binary.Left is IrReference { Reference: LocalReference or ParameterReference } && TypeOfNode(binary.Left) is { } leftType
            && IsNullableValue(leftType, out var held))
        {
            var heldInner = held.GenericArguments[0];
            var otherwise = _il.Create(OpCodes.Nop);
            var done = _il.Create(OpCodes.Nop);

            EmitAddress(binary.Left);
            _il.Emit(OpCodes.Call, _owner.GenericMember("System.Nullable`1", held, "get_HasValue", 0));
            _il.Emit(OpCodes.Brfalse, otherwise);
            EmitAddress(binary.Left);
            _il.Emit(OpCodes.Call, _owner.GenericMember("System.Nullable`1", held, "get_Value", 0));
            _il.Emit(OpCodes.Br, done);
            _il.Append(otherwise);
            EmitValue(binary.Right, heldInner);
            _il.Append(done);
            return heldInner;
        }

        var type = EmitValue(binary.Left, null);
        var end = _il.Create(OpCodes.Nop);

        if (IsNullableValue(type, out var nullable))
        {
            var inner = nullable.GenericArguments[0];
            var fallback = _il.Create(OpCodes.Nop);
            var temp = NewTemp(type);

            _il.Emit(OpCodes.Stloc, temp);
            _il.Emit(OpCodes.Ldloca, temp);
            _il.Emit(OpCodes.Call, _owner.GenericMember("System.Nullable`1", nullable, "get_HasValue", 0));
            _il.Emit(OpCodes.Brfalse, fallback);
            _il.Emit(OpCodes.Ldloca, temp);
            _il.Emit(OpCodes.Call, _owner.GenericMember("System.Nullable`1", nullable, "get_Value", 0));
            _il.Emit(OpCodes.Br, end);
            _il.Append(fallback);
            EmitValue(binary.Right, inner);
            _il.Append(end);
            return inner;
        }

        _il.Emit(OpCodes.Dup);
        _il.Emit(OpCodes.Brtrue, end);
        _il.Emit(OpCodes.Pop);
        EmitValue(binary.Right, type);
        _il.Append(end);
        return type;
    }

    /// <summary>The `Error` of a `Tq.Failable` or a `Tq.Failable<T>`.</summary>
    private CecilField FailableField(TypeReference failable, string name)
    {
        var definition = failable.FullName == _owner.Backend.Runtime.FailableName ? _owner.Backend.Runtime.Failable : _owner.Backend.Runtime.FailableOf;
        var field = definition.Fields.First(candidate => candidate.Name == name);
        // `Error` is a type of `Tq.Runtime`, which the signature of the field has to refer to from here.
        return new CecilField(field.Name, name == "Error" ? ErrorType : field.FieldType, failable);
    }

    /// <summary>`Tq.Error`, as the module the code goes to refers to it.</summary>
    private TypeReference ErrorType
    {
        get
        {
            var error = _owner.Backend.Runtime.Error;
            return error.Module == _target ? error : _target.ImportReference(error);
        }
    }

    /// <summary>
    /// `try x`: if the `!T` has an error, the function returns a `!U` with that error; if not, the value is the `T`.
    /// `try` can be anywhere in an expression: what was computed before it is thrown away when it returns
    /// (see DiscardBeforeEarlyLeaves).
    /// </summary>
    private TypeReference? EmitTry(IrUnary unary)
    {
        var type = EmitValue(unary.Operand, null);
        var failed = NewTemp(type);
        var ok = _il.Create(OpCodes.Nop);

        _il.Emit(OpCodes.Stloc, failed);
        _il.Emit(OpCodes.Ldloca, failed);
        _il.Emit(OpCodes.Ldfld, FailableField(type, "Error"));
        _il.Emit(OpCodes.Brfalse, ok);
        MarkEarlyLeave();

        var returnType = ReturnType;
        if (!IsFailable(returnType, out _))
        {
            Report("'try' returns the error from the function, which has to return a '!T'", unary.Location);
        }
        else
        {
            var result = NewTemp(returnType);
            _il.Emit(OpCodes.Ldloca, result);
            _il.Emit(OpCodes.Ldloca, failed);
            _il.Emit(OpCodes.Ldfld, FailableField(type, "Error"));
            _il.Emit(OpCodes.Stfld, FailableField(returnType, "Error"));
            _il.Emit(OpCodes.Ldloc, result);
            if (unary.Cleanup is { Length: > 0 } cleanup) EmitReturnThrough(cleanup, isError: true);
            else EmitReturnValue();
        }

        _il.Append(ok);
        if (type.FullName == _owner.Backend.Runtime.FailableName) return null;

        _il.Emit(OpCodes.Ldloca, failed);
        _il.Emit(OpCodes.Ldfld, FailableField(type, "Value"));
        return ((GenericInstanceType)type).GenericArguments[0];
    }

    /// <summary>`x.ignored()` / `x!`: the `!T` as a `?T`: the value, or null if there was an error. Nothing is left of a `!void`.</summary>
    private TypeReference? EmitIgnored(IrUnary unary)
    {
        var type = EmitValue(unary.Operand, null);
        if (type.FullName == _owner.Backend.Runtime.FailableName)
        {
            _il.Emit(OpCodes.Pop);
            return null;
        }

        var inner = ((GenericInstanceType)type).GenericArguments[0];
        var failed = NewTemp(type);
        var error = _il.Create(OpCodes.Nop);
        var end = _il.Create(OpCodes.Nop);

        _il.Emit(OpCodes.Stloc, failed);
        _il.Emit(OpCodes.Ldloca, failed);
        _il.Emit(OpCodes.Ldfld, FailableField(type, "Error"));
        _il.Emit(OpCodes.Brtrue, error);

        if (!inner.IsValueType)
        {
            _il.Emit(OpCodes.Ldloca, failed);
            _il.Emit(OpCodes.Ldfld, FailableField(type, "Value"));
            _il.Emit(OpCodes.Br, end);
            _il.Append(error);
            _il.Emit(OpCodes.Ldnull);
            _il.Append(end);
            return inner;
        }

        var nullable = new GenericInstanceType(Core("System.Nullable`1"));
        nullable.GenericArguments.Add(inner);
        var empty = NewTemp(nullable);

        _il.Emit(OpCodes.Ldloca, failed);
        _il.Emit(OpCodes.Ldfld, FailableField(type, "Value"));
        _il.Emit(OpCodes.Newobj, _owner.GenericMember("System.Nullable`1", nullable, ".ctor", 1));
        _il.Emit(OpCodes.Br, end);
        _il.Append(error);
        _il.Emit(OpCodes.Ldloca, empty);
        _il.Emit(OpCodes.Initobj, nullable);
        _il.Emit(OpCodes.Ldloc, empty);
        _il.Append(end);
        return nullable;
    }

    /// <summary>
    /// What a member that the compiler declares on its own types (`Nullable.unwrap`, `Failable.ignored`) stands for: its lowering.
    /// The operand is what the member is read or called on. Null (void) is the result of what gives nothing.
    /// </summary>
    private TypeReference? EmitIntrinsic(string owner, string member, IrExpression operand, SourceLocation location)
    {
        switch (owner, member)
        {
            case ("Nullable", "unwrap" or "value"):
                return EmitUnwrap(new IrUnary(location, UnaryOperator.Unwrap, operand));

            case ("Failable", "ignored"):
                return EmitIgnored(new IrUnary(location, UnaryOperator.Ignored, operand));

            // A copy of the value as it is: what is loaded is a copy already.
            case ("Cloneable", "clone"):
                return EmitValue(operand, null);

            default:
                Report($"The intrinsic '{owner}.{member}' is not known by this backend", location);
                return null;
        }
    }

    /// <summary>`x.unwrap()` / `x.value`: the `T` of a `?T`; if there is none, an `InvalidOperationException`.</summary>
    private TypeReference EmitUnwrap(IrUnary unary)
    {
        var type = EmitValue(unary.Operand, null);

        if (IsNullableValue(type, out var nullable))
        {
            var temp = NewTemp(type);
            _il.Emit(OpCodes.Stloc, temp);
            _il.Emit(OpCodes.Ldloca, temp);
            _il.Emit(OpCodes.Call, _owner.GenericMember("System.Nullable`1", nullable, "get_Value", 0));
            return nullable.GenericArguments[0];
        }

        var ok = _il.Create(OpCodes.Nop);
        _il.Emit(OpCodes.Dup);
        _il.Emit(OpCodes.Brtrue, ok);
        _il.Emit(OpCodes.Ldstr, "The value is null");
        _il.Emit(OpCodes.Newobj, _owner.ExceptionConstructor("System.InvalidOperationException"));
        _il.Emit(OpCodes.Throw);
        _il.Append(ok);
        return type;
    }

    private TypeReference? EmitBinary(IrBinary binary)
    {
        if (binary.Operator == BinaryOperator.Coalesce) return EmitCoalesce(binary);
        if (binary.Operator is BinaryOperator.Equal or BinaryOperator.NotEqual && (binary.Left is IrNull || binary.Right is IrNull))
            return EmitNullComparison(binary);

        if (binary.Operator is BinaryOperator.ShiftLeft or BinaryOperator.ShiftRight
            or BinaryOperator.ShiftLeftWrap or BinaryOperator.ShiftRightWrap)
            return EmitShift(binary);

        var common = CommonType(binary.Left, binary.Right);
        if (common == null) return null;

        var isComparison = binary.Operator >= BinaryOperator.Equal;
        var result = isComparison ? Core("System.Boolean") : common;

        if (common.FullName == "System.String")
        {
            EmitStringOperator(binary, common);
            return result;
        }

        // `?T` and `?T`: two values that are both nothing are equal, one that is and one that is not are different (`ceq` of two structs is not that).
        if (binary.Operator is BinaryOperator.Equal or BinaryOperator.ExactEqual or BinaryOperator.NotEqual or BinaryOperator.NotExactEqual
            && IsNullableValue(common, out var nullableOperands))
        {
            EmitNullableEquality(binary, common, nullableOperands);
            return result;
        }

        // Of a type that is not known until it is used (`T`, `anytype`), the values are compared as objects.
        if ((common is GenericParameter || common.FullName == "System.Object")
            && binary.Operator is BinaryOperator.Equal or BinaryOperator.ExactEqual or BinaryOperator.NotEqual or BinaryOperator.NotExactEqual)
        {
            EmitValue(binary.Left, common);
            if (common is GenericParameter) _il.Emit(OpCodes.Box, common);
            EmitValue(binary.Right, common);
            if (common is GenericParameter) _il.Emit(OpCodes.Box, common);

            _il.Emit(OpCodes.Call, Library("System.Object", "Equals", "System.Object", "System.Object"));
            if (binary.Operator is BinaryOperator.NotEqual or BinaryOperator.NotExactEqual)
            {
                _il.Emit(OpCodes.Ldc_I4_0);
                _il.Emit(OpCodes.Ceq);
            }

            return result;
        }

        // Saturating arithmetic, rounded division and powers have no instruction: they are helpers of `Tq.Ops`.
        if (UsesHelper(binary.Operator) && common.FullName != "System.Char") return EmitHelperOperator(binary, common);

        EmitValue(binary.Left, common);
        EmitValue(binary.Right, common);

        // The 128 bits integers are structs: they are compared with their own operators, not with `ceq`.
        if (isComparison && common.FullName is "System.Int128" or "System.UInt128" or RuneType)
        {
            var name = binary.Operator switch
            {
                BinaryOperator.Equal or BinaryOperator.ExactEqual => "op_Equality",
                BinaryOperator.NotEqual or BinaryOperator.NotExactEqual => "op_Inequality",
                BinaryOperator.Less => "op_LessThan",
                BinaryOperator.Greater => "op_GreaterThan",
                BinaryOperator.LessEqual => "op_LessThanOrEqual",
                _ => "op_GreaterThanOrEqual",
            };

            _il.Emit(OpCodes.Call, Library(common.FullName, name, common.FullName, common.FullName));
            return result;
        }

        if (common.FullName is "System.Int128" or "System.UInt128" && TryEmitWideArithmetic(binary.Operator, common.FullName))
            return result;

        var known = TryNum(common, out var number);

        switch (binary.Operator)
        {
            case BinaryOperator.Add or BinaryOperator.AddWrap or BinaryOperator.Sub or BinaryOperator.SubWrap
                or BinaryOperator.Mul or BinaryOperator.MulWrap or BinaryOperator.Div or BinaryOperator.Rest:
                if (!known || common.FullName == "System.Char")
                    Report($"The operator '{binary.Operator}' does not exist for '{common.Name}' in .NET", binary.Location);
                else
                    EmitArithmetic(binary.Operator, number, binary.Location);
            break;

            // The values on the stack are extended to 32 bits with their sign, so the result is already right for the smaller types.
            case BinaryOperator.BitAnd or BinaryOperator.BitOr or BinaryOperator.BitXor:
                if (!known || number.Float || common.FullName == "System.Char")
                    Report($"The operator '{binary.Operator}' does not exist for '{common.Name}' in .NET", binary.Location);
                else
                    _il.Emit(
                        binary.Operator == BinaryOperator.BitAnd
                            ? OpCodes.And
                            : binary.Operator == BinaryOperator.BitOr
                                ? OpCodes.Or
                                : OpCodes.Xor
                    );
            break;

            case BinaryOperator.Equal or BinaryOperator.ExactEqual:
                _il.Emit(OpCodes.Ceq);
            break;

            case BinaryOperator.NotEqual or BinaryOperator.NotExactEqual:
                _il.Emit(OpCodes.Ceq);
                _il.Emit(OpCodes.Ldc_I4_0);
                _il.Emit(OpCodes.Ceq);
            break;

            case BinaryOperator.Less:
                _il.Emit(known && number is { Float: false, Signed: false } ? OpCodes.Clt_Un : OpCodes.Clt); break;

            case BinaryOperator.Greater:
                _il.Emit(known && number is { Float: false, Signed: false } ? OpCodes.Cgt_Un : OpCodes.Cgt); break;

            // `a <= b` is not `a > b` (a number that is not a number is neither): unordered counts as greater.
            case BinaryOperator.LessEqual:
                _il.Emit(known && (number.Float || !number.Signed) ? OpCodes.Cgt_Un : OpCodes.Cgt);
                _il.Emit(OpCodes.Ldc_I4_0);
                _il.Emit(OpCodes.Ceq);
            break;

            case BinaryOperator.GreaterEqual:
                _il.Emit(known && (number.Float || !number.Signed) ? OpCodes.Clt_Un : OpCodes.Clt);
                _il.Emit(OpCodes.Ldc_I4_0);
                _il.Emit(OpCodes.Ceq);
            break;

            default:
                Report($"The operator '{binary.Operator}' cannot be emitted to .NET yet", binary.Location); break;
        }

        return result;
    }

    /// <summary>
    /// `a == b` of two `?T` of a value type: they are equal if neither has a value, or both have one and the values are equal.
    /// </summary>
    private void EmitNullableEquality(IrBinary binary, TypeReference common, GenericInstanceType nullable)
    {
        var left = NewTemp(common);
        var right = NewTemp(common);
        EmitValue(binary.Left, common);
        _il.Emit(OpCodes.Stloc, left);
        EmitValue(binary.Right, common);
        _il.Emit(OpCodes.Stloc, right);

        var different = _il.Create(OpCodes.Nop);
        var same = _il.Create(OpCodes.Nop);
        var end = _il.Create(OpCodes.Nop);

        _il.Emit(OpCodes.Ldloca, left);
        _il.Emit(OpCodes.Call, _owner.GenericMember("System.Nullable`1", nullable, "get_HasValue", 0));
        _il.Emit(OpCodes.Ldloca, right);
        _il.Emit(OpCodes.Call, _owner.GenericMember("System.Nullable`1", nullable, "get_HasValue", 0));
        _il.Emit(OpCodes.Bne_Un, different);

        // They have, or they have not, a value both.
        _il.Emit(OpCodes.Ldloca, left);
        _il.Emit(OpCodes.Call, _owner.GenericMember("System.Nullable`1", nullable, "get_HasValue", 0));
        _il.Emit(OpCodes.Brfalse, same);

        var element = nullable.GenericArguments[0];
        _il.Emit(OpCodes.Ldloca, left);
        _il.Emit(OpCodes.Call, _owner.GenericMember("System.Nullable`1", nullable, "get_Value", 0));
        _il.Emit(OpCodes.Ldloca, right);
        _il.Emit(OpCodes.Call, _owner.GenericMember("System.Nullable`1", nullable, "get_Value", 0));
        EmitEquality(element);
        _il.Emit(OpCodes.Br, end);

        _il.Append(different);
        _il.Emit(OpCodes.Ldc_I4_0);
        _il.Emit(OpCodes.Br, end);

        _il.Append(same);
        _il.Emit(OpCodes.Ldc_I4_1);

        _il.Append(end);
        if (binary.Operator is BinaryOperator.NotEqual or BinaryOperator.NotExactEqual)
        {
            _il.Emit(OpCodes.Ldc_I4_0);
            _il.Emit(OpCodes.Ceq);
        }
    }

    /// <summary>The two values on the stack, as one boolean: of the numbers `ceq`, of what is a struct of .NET its `op_Equality` or `Equals`.</summary>
    private void EmitEquality(TypeReference type)
    {
        if (type.FullName is "System.Int128" or "System.UInt128" or RuneType)
        {
            _il.Emit(OpCodes.Call, Library(type.FullName, "op_Equality", type.FullName, type.FullName));
            return;
        }

        if (type.IsPrimitive)
        {
            _il.Emit(OpCodes.Ceq);
            return;
        }

        // A struct of the program or of the runtime: the values are boxed and compared as objects.
        var held = NewTemp(type);
        _il.Emit(OpCodes.Stloc, held);
        _il.Emit(OpCodes.Box, type);
        _il.Emit(OpCodes.Ldloc, held);
        _il.Emit(OpCodes.Box, type);
        _il.Emit(OpCodes.Call, Library("System.Object", "Equals", "System.Object", "System.Object"));
    }

    /// <summary>An integer constant, as a value of the expected type; the 128 bits ones are built with their constructor.</summary>
    private TypeReference EmitInteger(BigInteger value, TypeReference? expected, SourceLocation location)
    {
        if (expected?.FullName is "System.Int128" or "System.UInt128")
        {
            var signed = expected.FullName == "System.Int128";
            var fits = signed
                ? value >= -(BigInteger.One << 127) && value < BigInteger.One << 127
                : value >= 0 && value < BigInteger.One << 128;

            if (!fits)
            {
                Report($"The literal {value} does not fit '{expected.FullName}'", location);
                value = 0;
            }

            var bits = value & ((BigInteger.One << 128) - 1);
            var constructor = _owner.Backend.Core.Find(expected.FullName)!.Methods.First(candidate =>
                candidate.IsConstructor && candidate.Parameters.Count == 2
                && candidate.Parameters.All(parameter => parameter.ParameterType.FullName == "System.UInt64")
            );

            _il.Emit(OpCodes.Ldc_I8, unchecked((long)(ulong)(bits >> 64)));
            _il.Emit(OpCodes.Ldc_I8, unchecked((long)(ulong)(bits & ulong.MaxValue)));
            _il.Emit(OpCodes.Newobj, _owner.Module.ImportReference(constructor));
            return Core(expected.FullName);
        }

        if (value >= (BigInteger)decimal.MinValue && value <= (BigInteger)decimal.MaxValue)
            return EmitNumber((decimal)value, false, expected, location);

        Report($"The literal {value} is too large for a number of .NET that is not 128 bits wide", location);
        _il.Emit(OpCodes.Ldc_I4_0);
        return Core("System.Int32");
    }

    // ---- Operators with no instruction: small static methods of `Tq.Ops`, in `Tq.Runtime`

    private static bool UsesHelper(BinaryOperator @operator) => @operator is
        BinaryOperator.AddOnBounds or BinaryOperator.SubOnBounds or BinaryOperator.MulOnBounds
        or BinaryOperator.DivFloor or BinaryOperator.DivCeil
        or BinaryOperator.Pow or BinaryOperator.PowWrap or BinaryOperator.PowOnBounds;

    private static bool TryIntegerRange(string typeName, out bool signed, out int bits)
    {
        (var known, signed, bits) = typeName switch
        {
            "System.SByte"   => (true, true, 8),
            "System.Byte"    => (true, false, 8),
            "System.Int16"   => (true, true, 16),
            "System.UInt16"  => (true, false, 16),
            "System.Int32"   => (true, true, 32),
            "System.UInt32"  => (true, false, 32),
            "System.Int64"   => (true, true, 64),
            "System.UInt64"  => (true, false, 64),
            "System.Int128"  => (true, true, 128),
            "System.UInt128" => (true, false, 128),
            _                => (false, false, 0),
        };

        return known;
    }

    /// <summary>
    /// The generic method `Name<T>(T a, T b)` of `Tq.Ops` (in `Tq.Runtime`, written in C#) with the integer type as `T`.
    /// </summary>
    private MethodReference OpsMethod(string name, TypeReference type)
    {
        var runtime = _owner.Backend.Runtime;
        var definition = runtime.Ops.Methods.First(method => method.Name == name && method.HasGenericParameters);
        var instance = new GenericInstanceMethod(_target.ImportReference(definition));
        instance.GenericArguments.Add(_target.ImportReference(_owner.Backend.Core.Require(runtime.Assembly.MainModule, type.FullName)));
        return instance;
    }

    /// <summary>
    /// `+|`, `-|`, `*|`, `/_`, `/^`, `**`, `**%` and `**|` of integers are calls to a helper of `Tq.Ops` (`Tq.Runtime`). Floats have
    /// `**`, `/_` and `/^` with `Math`. The 128 bits integers do it all with the operators of `Int128` and `UInt128`.
    /// </summary>
    private TypeReference? EmitHelperOperator(IrBinary binary, TypeReference common)
    {
        var @operator = binary.Operator;

        if (TryNum(common, out var number) && number.Float)
        {
            switch (@operator)
            {
                case BinaryOperator.Pow:
                {
                    EmitValue(binary.Left, common);
                    if (number.Bits == 32) _il.Emit(OpCodes.Conv_R8);
                    EmitValue(binary.Right, common);
                    if (number.Bits == 32) _il.Emit(OpCodes.Conv_R8);
                    _il.Emit(OpCodes.Call, Library("System.Math", "Pow", "System.Double", "System.Double"));
                    if (number.Bits == 32) _il.Emit(OpCodes.Conv_R4);
                    return common;
                }

                case BinaryOperator.DivFloor or BinaryOperator.DivCeil:
                {
                    EmitValue(binary.Left, common);
                    EmitValue(binary.Right, common);
                    _il.Emit(OpCodes.Div);
                    if (number.Bits == 32) _il.Emit(OpCodes.Conv_R8);
                    _il.Emit(OpCodes.Call, Library("System.Math",
                        @operator == BinaryOperator.DivFloor ? "Floor" : "Ceiling", "System.Double"));
                    if (number.Bits == 32) _il.Emit(OpCodes.Conv_R4);
                    return common;
                }

                default:
                    Report($"The operator '{@operator}' does not exist for '{common.Name}':"
                    + " a float has no bounds to saturate at or to wrap around", binary.Location);
                    return common;
            }
        }

        if (!TryIntegerRange(common.FullName, out var signed, out var bits))
        {
            Report($"The operator '{@operator}' does not exist for '{common.Name}' in .NET", binary.Location);
            return common;
        }

        var helper = OpsMethod(@operator.ToString(), common);

        EmitValue(binary.Left, common);
        EmitValue(binary.Right, common);
        _il.Emit(OpCodes.Call, helper);
        return common;
    }

    // ---- 128 bits: `Int128` and `UInt128` are structs, so everything is a call to their operators

    /// <summary>`+ - * / %` (and the `Wrap` ones) of the 128 bits integers: the checked operators throw when the result does not fit.</summary>
    private bool TryEmitWideArithmetic(BinaryOperator @operator, string type)
    {
        var name = @operator switch
        {
            BinaryOperator.Add     => "op_CheckedAddition",
            BinaryOperator.AddWrap => "op_Addition",
            BinaryOperator.Sub     => "op_CheckedSubtraction",
            BinaryOperator.SubWrap => "op_Subtraction",
            BinaryOperator.Mul     => "op_CheckedMultiply",
            BinaryOperator.MulWrap => "op_Multiply",
            BinaryOperator.Div     => "op_Division",
            BinaryOperator.Rest    => "op_Modulus",
            BinaryOperator.BitAnd  => "op_BitwiseAnd",
            BinaryOperator.BitOr   => "op_BitwiseOr",
            BinaryOperator.BitXor  => "op_ExclusiveOr",
            _                      => null,
        };

        if (name == null) return false;
        _il.Emit(OpCodes.Call, Library(type, name, type, type));
        return true;
    }

    /// <summary>Calls a static method of the 128 bits type that takes its own type (or none) and gives its own type or a bool.</summary>
    private void Call128(string type, string name, params string[] parameters) =>
        _il.Emit(OpCodes.Call, Library(type, name, parameters.Select(parameter => parameter == "T" ? type : parameter).ToArray()));

    /// <summary>
    /// Checked arithmetic throws when the result does not fit; the `Wrap` operators and the floats do not. A type
    /// smaller than 32 bits is computed as 32 and then cut to its size, checking it too.
    /// </summary>
    private void EmitArithmetic(BinaryOperator @operator, Num number, SourceLocation location)
    {
        var wraps = @operator is BinaryOperator.AddWrap or BinaryOperator.SubWrap or BinaryOperator.MulWrap;
        var checkedOperation = !wraps && !number.Float;

        switch (@operator)
        {
            case BinaryOperator.Add or BinaryOperator.AddWrap:
                _il.Emit(
                    !checkedOperation
                        ? OpCodes.Add
                        : number.Signed
                            ? OpCodes.Add_Ovf
                            : OpCodes.Add_Ovf_Un
                ); break;

            case BinaryOperator.Sub or BinaryOperator.SubWrap:
                _il.Emit(
                    !checkedOperation
                        ? OpCodes.Sub
                        : number.Signed
                            ? OpCodes.Sub_Ovf
                            : OpCodes.Sub_Ovf_Un
                ); break;

            case BinaryOperator.Mul or BinaryOperator.MulWrap:
                _il.Emit(
                    !checkedOperation
                        ? OpCodes.Mul
                        : number.Signed
                            ? OpCodes.Mul_Ovf
                            : OpCodes.Mul_Ovf_Un
                ); break;

            case BinaryOperator.Div:
                _il.Emit(number.Float || number.Signed ? OpCodes.Div : OpCodes.Div_Un);
                return;

            case BinaryOperator.Rest:
                _il.Emit(number.Float || number.Signed ? OpCodes.Rem : OpCodes.Rem_Un);
                return;

            default:
                Report($"The operator '{@operator}' cannot be emitted to .NET yet", location);
                return;
        }

        if (number.Float || number.Native || number.Bits >= 32) return;

        if (number.Bits == 8) _il.Emit(checkedOperation ? (number.Signed ? OpCodes.Conv_Ovf_I1 : OpCodes.Conv_Ovf_U1) : (number.Signed ? OpCodes.Conv_I1 : OpCodes.Conv_U1));
        else _il.Emit(checkedOperation ? (number.Signed ? OpCodes.Conv_Ovf_I2 : OpCodes.Conv_Ovf_U2) : (number.Signed ? OpCodes.Conv_I2 : OpCodes.Conv_U2));
    }

    /// <summary>
    /// `a << n`, `a >> n`, `a <<% n`, `a >>% n`. The amount of `<<` and `>>` has to be less than the size of `a`: a literal is checked
    /// while compiling, and any other amount when running (an `OverflowException`). The `%` ones take it modulo the size. `>>` keeps the sign
    /// of a signed `a`. The 128 bits integers are shifted by their own operators; a type smaller than 32 bits is shifted as 32 and then cut.
    /// </summary>
    private TypeReference? EmitShift(IrBinary binary)
    {
        var type = EmitValue(binary.Left, null);
        if (type == null) return null;

        var wide = type.FullName is "System.Int128" or "System.UInt128";
        if (!wide && (!TryNum(type, out var number) || number.Float || number.Native || type.FullName == "System.Char"))
        {
            Report($"The operator '{binary.Operator}' does not exist for '{type.Name}' in .NET", binary.Location);
            return null;
        }

        TryNum(type, out var size);
        var bits = wide ? 128 : size.Bits;
        var wraps = binary.Operator is BinaryOperator.ShiftLeftWrap or BinaryOperator.ShiftRightWrap;
        var toLeft = binary.Operator is BinaryOperator.ShiftLeft or BinaryOperator.ShiftLeftWrap;

        // The amount, as an `int32` on the stack.
        if (binary.Right is IrComptimeInt literal)
        {
            if (!wraps && literal.BigInteger >= bits)
            {
                Report(
                    $"The amount of the shift ({literal.BigInteger}) is not less than the size of '{type.Name}' ({bits} bits):{Environment.NewLine}"
                    + $"use '<<%' or '>>%' to take it modulo the size",
                    binary.Location
                );
                return type;
            }

            _il.Emit(OpCodes.Ldc_I4, (int)(wraps ? literal.BigInteger % bits : literal.BigInteger));
        }
        else
        {
            var amountType = EmitValue(binary.Right, null);
            if (amountType == null) return null;

            if (!TryNum(amountType, out var amount) || amount.Float || amountType.FullName == "System.Char")
            {
                Report($"The amount of a shift has to be an integer of up to 64 bits, not '{amountType.Name}'", binary.Right.Location);
                return type;
            }

            _il.Emit(amount.Signed ? OpCodes.Conv_I8 : OpCodes.Conv_U8);

            if (wraps)
            {
                _il.Emit(OpCodes.Ldc_I8, (long)(bits - 1));
                _il.Emit(OpCodes.And);
            }
            else
            {
                // Negative amounts are huge as unsigned, so one comparison covers both ends.
                var held = NewTemp(Core("System.Int64"));
                var fits = _il.Create(OpCodes.Nop);
                _il.Emit(OpCodes.Stloc, held);
                _il.Emit(OpCodes.Ldloc, held);
                _il.Emit(OpCodes.Ldc_I8, (long)bits);
                _il.Emit(OpCodes.Blt_Un, fits);
                _il.Emit(OpCodes.Ldstr, $"The amount of the shift is not less than the size of the type ({bits} bits)");
                _il.Emit(OpCodes.Newobj, _owner.ExceptionConstructor("System.OverflowException"));
                _il.Emit(OpCodes.Throw);
                _il.Append(fits);
                _il.Emit(OpCodes.Ldloc, held);
            }

            _il.Emit(OpCodes.Conv_I4);
        }

        if (wide)
        {
            _il.Emit(OpCodes.Call, Library(type.FullName, toLeft ? "op_LeftShift" : "op_RightShift", type.FullName, "System.Int32"));
            return type;
        }

        _il.Emit(
            toLeft
                ? OpCodes.Shl
                : size.Signed
                    ? OpCodes.Shr
                    : OpCodes.Shr_Un
        );

        // Shifted to the left, a type of less than 32 bits has bits above its size.
        if (toLeft && size.Bits < 32)
            _il.Emit(size.Bits == 8 ? (size.Signed ? OpCodes.Conv_I1 : OpCodes.Conv_U1) : (size.Signed ? OpCodes.Conv_I2 : OpCodes.Conv_U2));

        return type;
    }

    private void EmitStringOperator(IrBinary binary, TypeReference text)
    {
        EmitValue(binary.Left, text);
        EmitValue(binary.Right, text);

        switch (binary.Operator)
        {
            case BinaryOperator.Add:
                _il.Emit(OpCodes.Call, Library("System.String", "Concat", "System.String", "System.String"));
            break;

            case BinaryOperator.Equal or BinaryOperator.ExactEqual:
                _il.Emit(OpCodes.Call, Library("System.String", "op_Equality", "System.String", "System.String"));
            break;

            case BinaryOperator.NotEqual or BinaryOperator.NotExactEqual:
                _il.Emit(OpCodes.Call, Library("System.String", "op_Inequality", "System.String", "System.String"));
            break;

            case BinaryOperator.Less or BinaryOperator.Greater or BinaryOperator.LessEqual or BinaryOperator.GreaterEqual:
                _il.Emit(OpCodes.Call, Library("System.String", "CompareOrdinal", "System.String", "System.String"));
                _il.Emit(OpCodes.Ldc_I4_0);

                if (binary.Operator == BinaryOperator.Less)
                {
                    _il.Emit(OpCodes.Clt);
                }
                else if (binary.Operator == BinaryOperator.Greater)
                {
                    _il.Emit(OpCodes.Cgt);
                }
                else
                {
                    _il.Emit(binary.Operator == BinaryOperator.LessEqual ? OpCodes.Cgt : OpCodes.Clt);
                    _il.Emit(OpCodes.Ldc_I4_0);
                    _il.Emit(OpCodes.Ceq);
                }
            break;

            default:
                Report($"The operator '{binary.Operator}' does not exist for strings", binary.Location);
            break;
        }
    }

    private TypeReference? EmitUnary(IrUnary unary, TypeReference? expected, bool discard)
    {
        switch (unary.Operator)
        {
            case UnaryOperator.Not:
                EmitValue(unary.Operand, Core("System.Boolean"));
                _il.Emit(OpCodes.Ldc_I4_0);
                _il.Emit(OpCodes.Ceq);
                return Core("System.Boolean");

            case UnaryOperator.Negate:
            {
                var type = Emit(unary.Operand, expected);
                if (type == null) return null;
                if (type.FullName is "System.Int128" or "System.UInt128")
                    _il.Emit(OpCodes.Call, Library(type.FullName, "op_UnaryNegation", type.FullName));
                else
                    _il.Emit(OpCodes.Neg);
                return type;
            }

            // `~x`: `not`; a type smaller than 32 bits is cut back to its size (an unsigned one would keep the upper bits set).
            case UnaryOperator.BitNot:
            {
                var type = Emit(unary.Operand, expected);
                if (type == null) return null;

                if (type.FullName is "System.Int128" or "System.UInt128")
                {
                    _il.Emit(OpCodes.Call, Library(type.FullName, "op_OnesComplement", type.FullName));
                    return type;
                }

                if (!TryNum(type, out var number) || number.Float || type.FullName == "System.Char")
                {
                    Report($"The operator '~' does not exist for '{type.Name}' in .NET", unary.Location);
                    return null;
                }

                _il.Emit(OpCodes.Not);
                if (!number.Native && number.Bits == 8) _il.Emit(number.Signed ? OpCodes.Conv_I1 : OpCodes.Conv_U1);
                else if (!number.Native && number.Bits == 16) _il.Emit(number.Signed ? OpCodes.Conv_I2 : OpCodes.Conv_U2);
                return type;
            }

            case UnaryOperator.Increment or UnaryOperator.Decrement:
                return EmitIncrement(unary, discard);

            case UnaryOperator.Try:
                return EmitTry(unary);

            case UnaryOperator.Ignored:
                return EmitIgnored(unary);

            case UnaryOperator.Unwrap:
                return EmitUnwrap(unary);

            default:
                Report($"The operator '{unary.Operator}' cannot be emitted to .NET yet", unary.Location);
                return null;
        }
    }

    /// <summary>`++x`, `x++`, `--x` and `x--`. The value is only made when someone wants it.</summary>
    private TypeReference? EmitIncrement(IrUnary unary, bool discard)
    {
        var target = ResolveTarget(unary.Operand);
        if (target == null) return null;

        if (target.Slots > 1 || !TryNum(target.Type, out var number))
        {
            Report("Only a number that is a variable, a parameter or a field can be incremented in .NET yet", unary.Location);
            return null;
        }

        var step = unary.Operator == UnaryOperator.Increment ? BinaryOperator.Add : BinaryOperator.Sub;

        target.Prefix();
        if (target.Slots == 1) _il.Emit(OpCodes.Dup);
        target.Load();

        VariableDefinition? kept = null;
        if (!discard && unary.IsPostfix)
        {
            kept = NewTemp(target.Type);
            _il.Emit(OpCodes.Dup);
            _il.Emit(OpCodes.Stloc, kept);
        }

        EmitNumber(1, false, target.Type, unary.Location);
        EmitArithmetic(step, number, unary.Location);

        if (!discard && !unary.IsPostfix)
        {
            kept = NewTemp(target.Type);
            _il.Emit(OpCodes.Dup);
            _il.Emit(OpCodes.Stloc, kept);
        }

        target.Store();

        if (kept == null) return null;
        _il.Emit(OpCodes.Ldloc, kept);
        return target.Type;
    }

    // ---- Assignment

    /// <summary>Something that can be written (and read): what comes before the value, and how it is stored and loaded.</summary>
    private sealed record Target(TypeReference Type, int Slots, Action Prefix, Action Store, Action Load);

    /// <summary>`new D(null, &f)`: the delegate of a static function. D has the one constructor `(object, native int)`.</summary>
    private TypeReference EmitFunctionDelegate(IrFunctionDelegate function)
    {
        var delegateType = _owner.MapType(function.DelegateType, function.Location);

        if (function.Function is not TqFunction tq
            || !_owner.Backend.Definitions.TryGetValue(tq, out var definition) || definition is not MethodDefinition { IsStatic: true } method)
        {
            Report($"The function '{function.Function.Name}' is not a static function that is emitted, so it cannot be a '{delegateType.Name}'", function.Location);
            _il.Emit(OpCodes.Ldnull);
            return delegateType;
        }

        // The constructor of the type as it is named in the reference, so that it is found where the type is.
        var target = new MethodReference(".ctor", _owner.Module.TypeSystem.Void, delegateType) { HasThis = true };
        target.Parameters.Add(new ParameterDefinition(_owner.Module.TypeSystem.Object));
        target.Parameters.Add(new ParameterDefinition(_owner.Module.TypeSystem.IntPtr));

        // A delegate returns its value: a method that gives it through `out` is reached through one that returns it.
        if (_owner.Backend.OutResults.TryGetValue(method, out var outResult)) method = ReturningMethod(method, outResult);

        _il.Emit(OpCodes.Ldnull);
        _il.Emit(OpCodes.Ldftn, _owner.Use(method));
        _il.Emit(OpCodes.Newobj, target);
        return delegateType;
    }

    /// <summary>A static method of this type that calls `target` and returns what it gives through `out`.</summary>
    private MethodDefinition ReturningMethod(MethodDefinition target, TypeReference result)
    {
        if (target.HasGenericParameters || target.DeclaringType.HasGenericParameters)
        {
            Report($"The generic function '{target.Name}', overloaded by what it returns, cannot be a delegate in .NET yet", _function.SourceLocation);
            return target;
        }

        var host = _method.DeclaringType;
        var name = $"<{target.DeclaringType.Name}.{target.Name}>returning_{result.Name}";
        if (host.Methods.FirstOrDefault(candidate => candidate.Name == name) is { } existing) return existing;

        var method = new MethodDefinition(name,
            MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig, _owner.Module.ImportReference(result));
        foreach (var parameter in target.Parameters.Take(target.Parameters.Count - 1))
            method.Parameters.Add(new ParameterDefinition(parameter.Name, parameter.Attributes, _owner.Module.ImportReference(parameter.ParameterType)));

        var value = new VariableDefinition(method.ReturnType);
        method.Body.Variables.Add(value);
        method.Body.InitLocals = true;

        var il = method.Body.GetILProcessor();
        foreach (var parameter in method.Parameters) il.Emit(OpCodes.Ldarg, parameter);
        il.Emit(OpCodes.Ldloca, value);
        il.Emit(OpCodes.Call, _owner.Use(target));
        il.Emit(OpCodes.Ldloc, value);
        il.Emit(OpCodes.Ret);

        host.Methods.Add(method);
        return method;
    }

    /// <summary>`Delegate.Combine(d, f)` or `Delegate.Remove(d, f)`, cast back to the delegate (they give a `Delegate`).</summary>
    private TypeReference EmitDelegateChain(IrDelegateChain chain)
    {
        var delegateType = _owner.MapType(chain.DelegateType, chain.Location);

        EmitValue(chain.Current, delegateType);
        EmitValue(chain.Handler, delegateType);
        _il.Emit(OpCodes.Call, Library("System.Delegate", chain.Remove ? "Remove" : "Combine", "System.Delegate", "System.Delegate"));
        _il.Emit(OpCodes.Castclass, delegateType);
        return delegateType;
    }

    private TypeReference? EmitAssign(IrAssign assign, bool discard)
    {
        // The array of a block of the stack: `a = [1, 2]` writes the elements into it, and so does the declaration (the block is zeroed first).
        if (_types.Get(assign.Source) is ArrayTypeRef && StackBlockOf(assign.Target) is { } block) return EmitBlockAssign(assign, block, discard);

        var target = ResolveTarget(assign.Target);
        if (target == null) return null;

        // An array is memory that stays where it is: `a = [1, 2]` writes the elements into `a`. A declaration (`let [2]int a = b`)
        // is the exception, as it makes new memory, which is a copy of `b` (a literal already is new).
        if (target.Type is ArrayType && _types.Get(assign.Source) is ArrayTypeRef { Length: var length })
            return EmitArrayAssign(assign, target, length, discard);

        target.Prefix();
        EmitValue(assign.Source, target.Type);

        // The value the variable has is destroyed before the new one takes its place.
        if (assign.DestroyOld) EmitDestroy(new IrDestroy(assign.Location, assign.Target));

        VariableDefinition? kept = null;
        if (!discard)
        {
            kept = NewTemp(target.Type);
            _il.Emit(OpCodes.Dup);
            _il.Emit(OpCodes.Stloc, kept);
        }

        target.Store();
        SetAlive(assign.Target, true);

        if (kept == null) return null;
        _il.Emit(OpCodes.Ldloc, kept);
        return target.Type;
    }

    /// <summary>
    /// `[a, b, c]` of constants that fills an array of the same length, as the elements of a block of memory: each is stored where it goes, so the array
    /// that would be made to be copied does not exist. (Elements that are read from the array that is written, as in `a = [a[1], a[0]]`, are not constants:
    /// they are all evaluated before the first is stored.)
    /// </summary>
    private bool TryEmitConstantElements(IrExpression source, (VariableDefinition Pointer, TypeReference Element, int Length) block)
    {
        if (source is not IrArray { Elements: var elements } || elements.Length != block.Length || !elements.All(IsConstantElement)) return false;

        for (var i = 0; i < elements.Length; i++)
        {
            _il.Emit(OpCodes.Ldloc, block.Pointer);
            if (i != 0)
            {
                _il.Emit(OpCodes.Ldc_I4, i);
                _il.Emit(OpCodes.Conv_I);
                _il.Emit(OpCodes.Sizeof, block.Element);
                _il.Emit(OpCodes.Mul);
                _il.Emit(OpCodes.Add);
            }

            EmitValue(elements[i], block.Element);
            _il.Emit(OpCodes.Stobj, block.Element);
        }

        return true;
    }

    /// <summary>A literal, as written or as the type checker gave it the type of the elements (a conversion of a literal).</summary>
    private static bool IsConstantElement(IrExpression element) =>
        element is IrComptimeInt or IrComptimeDecimal or IrComptimeBool or IrConvert { Expression: IrComptimeInt or IrComptimeDecimal or IrComptimeBool };

    private TypeReference? EmitBlockAssign(IrAssign assign, (VariableDefinition Pointer, TypeReference Element, int Length) block, bool discard)
    {
        var slice = _owner.SliceOf(block.Element);

        // Constants that are all of the array are stored in it.
        if (TryEmitConstantElements(assign.Source, block))
        {
            SetAlive(assign.Target, true);
            return discard ? null : EmitBlockSlice(block);
        }

        var source = NewTemp(slice);

        // The source is evaluated first (a block that is declared in a loop may be the one it is read from).
        EmitValue(assign.Source, slice);
        _il.Emit(OpCodes.Stloc, source);
        if (assign.Target is IrLocal) EmitZeroBlock(block);

        _il.Emit(OpCodes.Ldloca, source);
        EmitBlockSlice(block);
        _il.Emit(OpCodes.Call, _owner.SliceMember(slice, "CopyTo", 1));
        SetAlive(assign.Target, true);

        if (discard) return null;
        return EmitBlockSlice(block);
    }

    private TypeReference? EmitArrayAssign(IrAssign assign, Target target, int length, bool discard)
    {
        if (assign.Target is IrLocal)
        {
            target.Prefix();
            EmitValue(assign.Source, target.Type);

            if (assign.Source is not IrArray)
            {
                _il.Emit(OpCodes.Callvirt, Library("System.Array", "Clone"));
                _il.Emit(OpCodes.Castclass, target.Type);
            }
        }
        else
        {
            // `Array.Copy(source, target, length)`: the source is evaluated first, then the array it is written to.
            EmitValue(assign.Source, target.Type);
            target.Prefix();
            target.Load();
            _il.Emit(OpCodes.Ldc_I4, length);
            _il.Emit(OpCodes.Call, Library("System.Array", "Copy", "System.Array", "System.Array", "System.Int32"));

            if (discard) return null;
            target.Prefix();
            target.Load();
            return target.Type;
        }

        if (discard)
        {
            target.Store();
            return null;
        }

        var kept = NewTemp(target.Type);
        _il.Emit(OpCodes.Dup);
        _il.Emit(OpCodes.Stloc, kept);
        target.Store();
        _il.Emit(OpCodes.Ldloc, kept);
        return target.Type;
    }

    private Target? ResolveTarget(IrExpression expression)
    {
        switch (expression)
        {
            case IrLocal local:
                return BoxOf(local) is { } declaredBox ? NewBoxTarget(GetLocal(local), declaredBox) : LocalTarget(GetLocal(local));

            case IrReference { Reference: LocalReference local }:
                return LocalTarget(GetLocal(local.Local));

            case IrReference { Reference: ParameterReference parameter }:
            {
                var definition = ParameterOf(parameter.Parameter);

                // `*T` of a value: what it points to is written.
                if (definition.ParameterType is ByReferenceType reference)
                {
                    return new Target(
                        reference.ElementType,
                        1,
                        () => _il.Emit(OpCodes.Ldarg, definition),
                        () => _il.Emit(OpCodes.Stobj, reference.ElementType),
                        () => _il.Emit(OpCodes.Ldobj, reference.ElementType)
                    );
                }

                return new Target(
                    definition.ParameterType,
                    0,
                    () => { },
                    () => _il.Emit(OpCodes.Starg, definition),
                    () => _il.Emit(OpCodes.Ldarg, definition)
                );
            }

            case IrReference { Reference: IrField field }:
                return MemberTarget(field.Field, null, expression.Location);

            case IrReference { Reference: BackingFieldReference backing }:
                return MemberTarget(backing.Property, null, expression.Location);

            case IrAccess { access.Reference: IrField field } access:
                return MemberTarget(field.Field, access.baseExpr, expression.Location);

            case IrAccess { access.Reference: BackingFieldReference backing }:
                return MemberTarget(backing.Property, null, expression.Location);

            // An element of a slice.
            case IrIndex { Indices.Length: 1 } index:
            {
                // An element of a slice: the `ref T` of `memory.Span[i]`, so it is read with `ldobj` and written with `stobj`.
                if (_types.Get(index.Target) is SliceTypeRef sliceType)
                {
                    var slice = _owner.SliceOf(_owner.MapType(sliceType.Element, index.Location));
                    var elementType = slice.GenericArguments[0];
                    return new Target(elementType, 1,
                        () => EmitSliceElement(index.Target, slice, () => EmitValue(index.Indices[0], Core("System.Int32"))),
                        () => _il.Emit(OpCodes.Stobj, elementType),
                        () => _il.Emit(OpCodes.Ldobj, elementType)
                    );
                }

                if (StackBlockOf(index.Target) is { } blockTarget)
                {
                    return new Target(blockTarget.Element, 1,
                        () => EmitBlockElement(blockTarget, () =>
                        {
                            EmitValue(index.Indices[0], Core("System.Int32"));
                            KeepElementIndex(index);
                        }),
                        () => _il.Emit(OpCodes.Stobj, blockTarget.Element),
                        () => _il.Emit(OpCodes.Ldobj, blockTarget.Element)
                    );
                }

                var arrayType = TypeOfNode(index.Target) as ArrayType;
                if (arrayType == null && _types.Get(index.Target) is ArrayTypeRef array)
                    arrayType = new ArrayType(_owner.MapType(array.Element, index.Location));

                if (arrayType == null)
                {
                    Report("Only an element of a slice can be assigned by index in .NET yet", index.Location);
                    return null;
                }

                var element = arrayType.ElementType;
                return new Target(element, 2,
                    () =>
                    {
                        EmitValue(index.Target, null);
                        EmitValue(index.Indices[0], Core("System.Int32"));
                        KeepElementIndex(index);
                    },
                    () => _il.Emit(OpCodes.Stelem_Any, element),
                    () => _il.Emit(OpCodes.Ldelem_Any, element)
                );
            }

            default:
                Report("This cannot be assigned to in .NET yet", expression.Location);
                return null;
        }
    }

    private Target LocalTarget(VariableDefinition variable) => new(
        variable.VariableType,
        0,
        () => { },
        () => _il.Emit(OpCodes.Stloc, variable),
        () => _il.Emit(OpCodes.Ldloc, variable)
    );

    private Target? MemberTarget(object member, IrExpression? baseExpr, SourceLocation location)
    {
        switch (member)
        {
            case TqField field when _owner.Backend.Definitions.TryGetValue(field, out var definition) && definition is FieldDefinition fieldDefinition:
            {
                var tqHost = TqHost(fieldDefinition.IsStatic ? null : baseExpr, fieldDefinition.DeclaringType);
                return tqHost != null
                    ? FieldTarget(
                        OnHost(_owner.Use(fieldDefinition), tqHost),
                        fieldDefinition.IsStatic,
                        Instantiate(fieldDefinition.FieldType, [], tqHost.GenericArguments),
                        fieldDefinition.DeclaringType,
                        baseExpr
                    )
                    : FieldTarget(_owner.Use(fieldDefinition), fieldDefinition.IsStatic, fieldDefinition.FieldType, fieldDefinition.DeclaringType, baseExpr);
            }

            case TqProperty property when _owner.Backend.BackingFields.TryGetValue(property, out var backing):
                return FieldTarget(_owner.Use(backing), backing.IsStatic, backing.FieldType, backing.DeclaringType, null);

            case DotnetField { IsConstant: false } dotnetField:
            {
                var reference = _owner.Module.ImportReference(dotnetField.Reference);
                var host = dotnetField.IsStatic ? null : HostOf(baseExpr);
                if (host != null) reference = OnHost(reference, host);
                
                return FieldTarget(
                    reference,
                    dotnetField.IsStatic,
                    Instantiate(reference.FieldType, [], host?.GenericArguments),
                    reference.DeclaringType,
                    baseExpr
                );
            }

            case DotnetProperty { Getter: { } getter, Setter: { } setter }:
            {
                var get = _owner.Module.ImportReference(getter);
                var set = _owner.Module.ImportReference(setter);
                var isInstance = set.HasThis;

                var host = isInstance ? HostOf(baseExpr, get.DeclaringType) : null;
                if (host != null)
                {
                    get = OnHost(get, host);
                    set = OnHost(set, host);
                }

                return new Target(
                    Instantiate(get.ReturnType, [], host?.GenericArguments),
                    isInstance ? 1 : 0,
                    () =>
                    { if (isInstance) EmitFieldReceiver(baseExpr, set.DeclaringType); },
                    () => _il.Emit(isInstance && !set.DeclaringType.IsValueType ? OpCodes.Callvirt : OpCodes.Call, set),
                    () => _il.Emit(isInstance && !get.DeclaringType.IsValueType ? OpCodes.Callvirt : OpCodes.Call, get)
                );
            }

            default:
                Report($"The member '{(member as IMember)?.Name ?? member.ToString()}' cannot be assigned in .NET yet", location);
                return null;
        }
    }

    private Target FieldTarget(CecilField field, bool isStatic, TypeReference type, TypeReference declaring, IrExpression? baseExpr)
    {
        if (isStatic)
            return new Target(
                type,
                0,
                () => { },
                () => _il.Emit(OpCodes.Stsfld, field),
                () => _il.Emit(OpCodes.Ldsfld, field)
            );

        return new Target(
            type,
            1,
            () => EmitFieldReceiver(baseExpr, declaring),
            () => _il.Emit(OpCodes.Stfld, field),
            () => _il.Emit(OpCodes.Ldfld, field)
        );
    }
    
    private void ImportBody()
    {
        var body = _method.Body;

        foreach (var variable in body.Variables)
            variable.VariableType = Imported(variable.VariableType);

        foreach (var handler in body.ExceptionHandlers)
            if (handler.CatchType != null) handler.CatchType = Imported(handler.CatchType);

        foreach (var instruction in body.Instructions)
        {
            instruction.Operand = instruction.Operand switch
            {
                TypeReference type                              => Imported(type),
                CecilField field and not FieldDefinition    => ImportMember(field),
                MethodReference method and not MethodDefinition => ImportMember(method),
                var other                                       => other,
            };
        }
    }

    private CecilField ImportMember(CecilField field)
    {
        if (field.DeclaringType.Module == _target && field.FieldType.Module == _target) return field;

        var declaring = Imported(field.DeclaringType);
        var copy = new CecilField(field.Name, Imported(field.FieldType), declaring);
        return _target.ImportReference(copy);
    }

    private MethodReference ImportMember(MethodReference method)
    {
        if (method is GenericInstanceMethod instance)
        {
            var element = ImportMember(instance.ElementMethod);
            var result = new GenericInstanceMethod(element);
            foreach (var argument in instance.GenericArguments) result.GenericArguments.Add(Imported(argument));
            return result;
        }

        var declaring = Imported(method.DeclaringType);
        var copy = new MethodReference(method.Name, Imported(method.ReturnType), declaring)
        {
            HasThis           = method.HasThis,
            ExplicitThis      = method.ExplicitThis,
            CallingConvention = method.CallingConvention,
        };

        foreach (var parameter in method.Parameters)
            copy.Parameters.Add(new ParameterDefinition(Imported(parameter.ParameterType)));

        foreach (var generic in method.GenericParameters)
            copy.GenericParameters.Add(new GenericParameter(generic.Name, copy));

        return copy;
    }
}
