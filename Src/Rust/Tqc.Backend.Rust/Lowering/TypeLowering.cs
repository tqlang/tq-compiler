using Tqc.Backend.Rust.Ast;
using Tqc.IR.References;

namespace Tqc.Backend.Rust.Lowering;

internal static class TypeLowering
{
    private static readonly HashSet<string> Keywords =
    [
        "as", "break", "const", "continue", "crate", "else", "enum", "extern", "false", "fn", "for", "if", "impl", "in", "let", "loop", "match",
        "mod", "move", "mut", "pub", "ref", "return", "self", "Self", "static", "struct", "super", "trait", "true", "type", "unsafe", "use",
        "where", "while", "async", "await", "dyn", "abstract", "become", "box", "do", "final", "macro", "override", "priv", "typeof",
        "unsized", "virtual", "yield", "try", "gen",
    ];

    /// <summary>A name of Tq as a name of Rust: the words that Rust reserves are written raw (`r#type`).</summary>
    public static string Identifier(string name) => Keywords.Contains(name) ? $"r#{name}" : name;

    /// <summary>
    /// The primitive types by the name of their struct: `Bool`, `Integer(true, 32)` (`i32`), `Float(64)`, `NaturalInteger(true)` (`int`, 64 bits in
    /// this target: see `RustBackend.Abi`) and `NativeInteger(false)` (`uptr`).
    /// </summary>
    public static string? PrimitiveName(ITypeRef type)
    {
        if (type is not StructTypeReference reference) return null;

        var name = reference.Struct.Name;
        if (name == "Bool") return "bool";

        var open = name.IndexOf('(');
        if (open < 0) return null;
        var arguments = name[(open + 1)..^1].Split(',', StringSplitOptions.TrimEntries);

        return name[..open] switch
        {
            "Integer" when arguments.Length == 2 && int.TryParse(arguments[1], out var bits) => $"{(arguments[0] == "true" ? 'i' : 'u')}{bits}",
            "NaturalInteger" when arguments.Length == 1 => arguments[0] == "true" ? "i64" : "u64",
            "NativeInteger" when arguments.Length == 1 => arguments[0] == "true" ? "isize" : "usize",
            "Float" when arguments.Length == 1 => $"f{arguments[0]}",
            _ => null,
        };
    }

    public static bool IsInteger(ITypeRef? type) => PrimitiveName(type!) is { } name && name != "bool" && name[0] is 'i' or 'u';

    public static bool IsSigned(ITypeRef? type) => PrimitiveName(type!) is { } name && name[0] == 'i';

    public static bool IsFloat(ITypeRef? type) => PrimitiveName(type!) is "f32" or "f64";

    /// <summary>The type in Rust, or null when it cannot be written yet.</summary>
    public static RsType? Lower(ITypeRef? type) => type switch
    {
        null => null,
        ArrayTypeRef array when Lower(array.Element) is { } element => new RsArrayType(element, array.Length),
        _ when PrimitiveName(type) is { } name => new RsPathType(name),
        StructTypeReference { Struct.Name: "Void" } => new RsUnitType(),
        _ => null,
    };

    /// <summary>The type as a piece of a name, to tell the overloads of a function apart.</summary>
    public static string Mangle(ITypeRef type) => type switch
    {
        ArrayTypeRef array => $"arr{array.Length}_{Mangle(array.Element)}",
        _ => new string(type.ToString()!.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray()),
    };
}
