using Mono.Cecil;
using Mono.Cecil.Cil;
using Tqc.IR.Nodes;

namespace Tqc.Backend.Cecil;

/// <summary>`value catch(error) { ... }`: the `T` of a `!T`; if it has an error, the block runs and `break value` gives the `T`.</summary>
internal sealed partial class BodyEmitter
{
    private TypeReference? EmitCatch(IrCatch caught, bool discard)
    {
        var type = EmitValue(caught.Operand, null);
        var failable = NewTemp(type);
        var error = _il.Create(OpCodes.Nop);
        var done = _il.Create(OpCodes.Nop);

        var valueType = type.FullName == _owner.Backend.Runtime.FailableName ? null : ((GenericInstanceType)type).GenericArguments[0];
        var result = discard || valueType == null ? null : NewTemp(valueType);

        _il.Emit(OpCodes.Stloc, failable);
        _il.Emit(OpCodes.Ldloca, failable);
        _il.Emit(OpCodes.Ldfld, FailableField(type, "Error"));
        _il.Emit(OpCodes.Brtrue, error);

        if (result != null)
        {
            _il.Emit(OpCodes.Ldloca, failable);
            _il.Emit(OpCodes.Ldfld, FailableField(type, "Value"));
            _il.Emit(OpCodes.Stloc, result);
        }

        _il.Emit(OpCodes.Br, done);
        _il.Append(error);

        if (caught.Error is { } binding)
        {
            var named = GetLocal(binding);
            _boxedLocals.Remove(binding);
            _il.Emit(OpCodes.Ldloca, failable);
            _il.Emit(OpCodes.Ldfld, FailableField(type, "Error"));
            _il.Emit(OpCodes.Stloc, named);
        }

        _catches.Push(new CatchTarget(done, result, _breakTargets.Count, _protected));
        var outerBraced = _bracedElsewhere;
        _bracedElsewhere = caught.Body;
        EmitStatement(caught.Body);
        _bracedElsewhere = outerBraced;
        _catches.Pop();

        _il.Append(done);
        if (caught.Body.EndLocation is { } closing) MarkEndOfBlockAt(done, closing);
        if (result == null) return null;

        _il.Emit(OpCodes.Ldloc, result);
        return valueType;
    }

    /// <summary>`break value`: the value of the closest `catch`, whose block is left.</summary>
    private void EmitCatchValue(IrBreak statement)
    {
        if (!_catches.TryPeek(out var target))
        {
            Report("'break <value>' outside of a 'catch'", statement.Location);
            return;
        }

        if (target.Result != null)
        {
            EmitValue(statement.Value!, target.Result.VariableType);
            _il.Emit(OpCodes.Stloc, target.Result);
        }
        else EmitDiscard(statement.Value!);

        if (statement.Cleanup != null) foreach (var cleanup in statement.Cleanup) EmitStatement(cleanup);
        _il.Emit(_protected > target.Protected ? OpCodes.Leave : OpCodes.Br, target.Done);
    }
}
