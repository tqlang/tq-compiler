using Tqc.Backend.Rust.Ast;
using Tqc.Diagnostics;
using Tqc.IR;
using Tqc.IR.ProgramMembers.Tq;
using Tqc.IR.References;

namespace Tqc.Backend.Rust.Lowering;

/// <summary>A struct by value: the `struct`, an `impl` with its constructors and functions, and an `impl Drop` for the destructor.</summary>
internal sealed class StructLowering(ModuleLowering owner, TqModule module, TqStruct @struct, DiagnosticBag diagnostics)
{
    private string Name => owner.NameOf(@struct)!;

    public IEnumerable<RsItem> Lower()
    {
        if (@struct.Extends != null || @struct.Implements.Count > 0 || @struct.IsAbstract || @struct.IsReference || @struct.Parameters.Count > 0)
        {
            diagnostics.ReportError(new RustBackendError($"The struct '{@struct.Name}' extends, implements, is abstract or generic: that cannot be written for Rust yet (phase 6 of the plan)", @struct.SourceLocation));
            yield break;
        }

        var fields = @struct.Members.Values.OfType<TqField>().ToList();
        var lowered = new List<RsField>();
        foreach (var field in fields)
        {
            var type = owner.LowerType(ModuleLowering.FieldType(field));
            if (type == null)
            {
                diagnostics.ReportError(new RustBackendError($"The type of the field '{field.Name}' cannot be written for Rust yet", field.SourceLocation));
                yield break;
            }

            lowered.Add(new RsField(TypeLowering.Identifier(field.Name), type));
        }

        if (@struct.Members.Values.Any(member => member is TqProperty))
        {
            diagnostics.ReportError(new RustBackendError($"The struct '{@struct.Name}' has properties: they cannot be written for Rust yet", @struct.SourceLocation));
            yield break;
        }

        yield return new RsStruct(Name, lowered, owner.IsCopy(@struct) ? ["Clone", "Copy"] : ["Clone"], @struct.SourceLocation);

        var functions = new List<RsFn>();

        // The constructors: `new` when there is one, `new_0`, `new_1`... when there are more. A struct with none has the one of its field values.
        if (@struct.Constructors.Count == 0)
            functions.Add(DefaultConstructor(fields));
        else
            for (var i = 0; i < @struct.Constructors.Count; i++)
                if (owner.BodyOf(@struct.Constructors[i])?.LowerConstructor(@struct.Constructors.Count == 1 ? "new" : $"new_{i}", Name, fields) is { } constructor)
                    functions.Add(constructor);

        foreach (var function in ModuleLowering.StructFunctions(@struct))
        {
            if (function is TqConstructor or TqDestructor) continue;
            var name = owner.MethodName(function);
            if (owner.BodyOf(function)?.LowerMethod(name) is { } method) functions.Add(method);
        }

        yield return new RsImpl(Name, functions);

        if (@struct.Destructor != null && owner.BodyOf(@struct.Destructor)?.LowerMethod("drop", forceMutable: true) is { } destructor)
            yield return new RsImpl(Name, [destructor], Trait: "Drop");
    }

    /// <summary>`new T()` of a struct that declares no constructor: every field gets its value.</summary>
    private RsFn DefaultConstructor(IReadOnlyList<TqField> fields)
    {
        var holder = new BodyLowering(owner, module, new TqFunction("fields", @struct.SourceLocation) { Parameters = [] }, diagnostics);
        var values = fields.Select(field => (TypeLowering.Identifier(field.Name), holder.FieldValue(field))).ToList();
        return new RsFn("new", [], new RsPathType(Name), new RsBlock([new RsTail(new RsStructLit(Name, values))]), Origin: @struct.SourceLocation);
    }
}
