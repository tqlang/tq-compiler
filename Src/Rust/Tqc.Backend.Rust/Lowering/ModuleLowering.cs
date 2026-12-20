using Tqc.Backend.Rust.Ast;
using Tqc.Core;
using Tqc.Diagnostics;
using Tqc.IR.Nodes;
using Tqc.IR.ProgramMembers;
using Tqc.IR.ProgramMembers.Tq;
using Tqc.IR.References;

namespace Tqc.Backend.Rust.Lowering;

/// <summary>
/// The IR of a module as the AST of a crate. Phase 1 of the plan: the functions of the namespaces, with the primitive numbers, `bool` and
/// arrays of them, and the flow of control. What is not written yet is reported, not guessed.
/// </summary>
internal sealed class ModuleLowering(TqModule module, string moduleName, bool isEntry, DiagnosticBag diagnostics)
{
    private readonly Dictionary<TqFunction, string> _names = new(ReferenceEqualityComparer.Instance);
    private readonly List<TqFunction> _functions = [];

    public RsCrate Lower()
    {
        Collect(module.RootNamespace, prefix: "");

        var items = new List<RsItem>();
        foreach (var function in _functions.OrderBy(function => _names[function], StringComparer.Ordinal))
        {
            var lowered = new BodyLowering(this, module, function, diagnostics).Lower(_names[function]);
            if (lowered != null) items.Add(lowered);
        }

        // A `main` that gives an integer is the exit code of the program: Rust's `main` has none, so it goes through `exit`.
        if (items.OfType<RsFn>().FirstOrDefault(function => function.Name == EntryName) is { Return: RsPathType { Name: "i32" or "i64" or "u8" or "u32" or "u64" or "i8" or "i16" or "u16" or "isize" or "usize" } } entry)
        {
            items[items.IndexOf(entry)] = entry with { Name = "tq_main" };
            items.Add(new RsFn("main", [], null, new RsBlock([
                new RsExprStmt(new RsCall(new RsName("std::process::exit"), [new RsCast(new RsCall(new RsName("tq_main"), []), new RsPathType("i32"))])),
            ])));
        }

        return new RsCrate(moduleName, items);
    }

    private const string EntryName = "main";

    internal string NameOf(TqFunction function) => _names.TryGetValue(function, out var name) ? name : function.Name;

    internal bool Knows(TqFunction function) => _names.ContainsKey(function);

    private void Collect(TqNamespace @namespace, string prefix)
    {
        foreach (var member in @namespace.Members.Values)
        {
            switch (member)
            {
                case TqFunction function:
                    Add(function, prefix, overloaded: false);
                    break;

                case TqFunctionGroup group:
                    foreach (var function in group.Functions) Add(function, prefix, overloaded: group.Functions.Count() > 1);
                    break;

                case TqStruct @struct:
                    diagnostics.ReportError(new RustBackendError($"The struct '{@struct.Name}' cannot be written for Rust yet (phase 2 of the plan)", @struct.SourceLocation));
                    break;
            }
        }

        foreach (var (name, child) in @namespace.Namespaces) Collect(child, prefix + name + "__");
    }

    /// <summary>Rust has no overloads: each one gets the types of its parameters in the name.</summary>
    private void Add(TqFunction function, string prefix, bool overloaded)
    {
        var entryPoint = prefix == "" && function.Name == "main" && isEntry && (function.Parameters?.Length ?? 0) == 0;
        var name = prefix + TypeLowering.Identifier(function.Name);
        if (overloaded && !entryPoint)
            name += "__" + string.Join("_", (function.Parameters ?? []).Select(parameter => TypeLowering.Mangle(TypeExpressions.Raw(parameter.Type))));

        _names[function] = entryPoint ? "main" : name;
        _functions.Add(function);
    }
}
