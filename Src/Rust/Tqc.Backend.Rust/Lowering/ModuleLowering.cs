using Tqc.Backend.Rust.Ast;
using Tqc.Core;
using Tqc.Diagnostics;
using Tqc.IR.Nodes;
using Tqc.IR.ProgramMembers;
using Tqc.IR.ProgramMembers.Tq;
using Tqc.IR.References;

namespace Tqc.Backend.Rust.Lowering;

/// <summary>
/// The IR of a module as the AST of a crate: the functions and the structs of its namespaces. What is not written yet is reported, not guessed.
/// A struct by value is a `struct` of Rust: if it has no destructor and its fields are `Copy`, it is `Copy` (a copy is a bitwise copy, as in Tq);
/// otherwise a copy is a move, and a parameter is a reference. The destructor is the `Drop`, so the destruction at the end of a scope is Rust's.
/// </summary>
internal sealed class ModuleLowering(TqModule module, string moduleName, bool isEntry, DiagnosticBag diagnostics)
{
    private readonly Dictionary<TqFunction, string> _names = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<TqStruct, string> _structs = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<TqStruct, bool> _copy = new(ReferenceEqualityComparer.Instance);
    private readonly List<TqFunction> _functions = [];
    private readonly List<TqStruct> _structList = [];
    private readonly Dictionary<TqFunction, BodyLowering> _bodies = new(ReferenceEqualityComparer.Instance);

    private const string EntryName = "main";

    public RsCrate Lower()
    {
        Collect(module.RootNamespace, prefix: "");

        // What each function writes to is known before any call is written: a parameter that is written to is `&mut`.
        foreach (var function in _functions.Concat(_structList.SelectMany(StructFunctions)))
            _bodies[function] = new BodyLowering(this, module, function, diagnostics);

        // A call depends on what its callee writes to, so this runs until nothing changes.
        var changed = true;
        for (var round = 0; changed && round < 20; round++)
        {
            changed = false;
            foreach (var body in _bodies.Values) changed |= body.Prepare();
        }

        var items = new List<RsItem>();
        foreach (var @struct in _structList) items.AddRange(new StructLowering(this, module, @struct, diagnostics).Lower());

        foreach (var function in _functions.OrderBy(function => _names[function], StringComparer.Ordinal))
            if (_bodies[function].Lower(_names[function]) is { } lowered) items.Add(lowered);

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

    internal BodyLowering? BodyOf(TqFunction function) => _bodies.GetValueOrDefault(function);

    internal string NameOf(TqFunction function) => _names.TryGetValue(function, out var name) ? name : function.Name;

    internal bool Knows(TqFunction function) => _names.ContainsKey(function) || _bodies.ContainsKey(function);

    /// <summary>The name of a function of a struct: overloads get the types of their parameters in the name.</summary>
    internal string MethodName(TqFunction function)
    {
        var name = TypeLowering.Identifier(function.Name);
        if (function.Owner is TqStruct @struct && @struct.Members.GetValueOrDefault(function.Name) is TqFunctionGroup { Functions: var group } && group.Count() > 1)
            name += "__" + string.Join("_", (function.Parameters ?? []).Select(parameter => TypeLowering.Mangle(TypeExpressions.Raw(parameter.Type))));
        return name;
    }

    internal static ITypeRef? FieldType(TqField field) => field.InferredType ?? (field.Type == null ? null : TypeExpressions.Raw(field.Type));

    internal string? NameOf(TqStruct @struct) => _structs.GetValueOrDefault(@struct);

    internal static IEnumerable<TqFunction> StructFunctions(TqStruct @struct) =>
        @struct.Constructors.Cast<TqFunction>()
            .Concat(@struct.Destructor == null ? [] : [@struct.Destructor])
            .Concat(@struct.Members.Values.SelectMany(member => member switch
            {
                TqFunction function => [function],
                TqFunctionGroup group => group.Functions,
                _ => Enumerable.Empty<TqFunction>(),
            }));

    /// <summary>The type in Rust, or null when it cannot be written yet.</summary>
    internal RsType? LowerType(ITypeRef? type) => type switch
    {
        StructTypeReference { Struct: TqStruct @struct } when _structs.TryGetValue(@struct, out var name) => new RsPathType(name),
        ArrayTypeRef array when LowerType(array.Element) is { } element => new RsArrayType(element, array.Length),
        _ => TypeLowering.Lower(type),
    };

    /// <summary>
    /// Whether a value of the type is copied bit by bit in Rust: the numbers, `bool`, the arrays of those and the structs that have no destructor
    /// and only fields like that. Any other value is moved, and passed to a function by reference.
    /// </summary>
    internal bool IsCopy(ITypeRef? type) => type switch
    {
        null => false,
        ArrayTypeRef array => IsCopy(array.Element),
        StructTypeReference { Struct: TqStruct @struct } => IsCopy(@struct),
        _ => TypeLowering.PrimitiveName(type) != null,
    };

    internal bool IsCopy(TqStruct @struct)
    {
        if (_copy.TryGetValue(@struct, out var known)) return known;
        _copy[@struct] = false; // a struct that holds itself by value is not a thing: the cycle ends as "not Copy"

        var result = @struct.Destructor == null && !@struct.DeclaresDestructor
                     && @struct.Members.Values.OfType<TqField>().All(field => IsCopy(FieldType(field)));
        return _copy[@struct] = result;
    }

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
                    _structs[@struct] = prefix + TypeLowering.Identifier(@struct.Name);
                    _structList.Add(@struct);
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
