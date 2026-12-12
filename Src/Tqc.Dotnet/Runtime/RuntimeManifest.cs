using Tqc.Dotnet.ProgramMembers;
using Tqc.Dotnet.ModuleBuilder;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tqc.Dotnet.Runtime;

/// <summary>
/// What the preprocessor learned of `Tq.Runtime.dll` and the final assembly no longer says (the attributes are gone from it):
/// what each member is for, which ones link weakly and which ones Tq does not see. The members are named by the `FullName` that
/// Cecil gives them in the processed assembly.
/// </summary>
public sealed class RuntimeManifest
{
    /// <summary>The role (`Tq.TqRoleKind`) of a type or a method, by the name of the member.</summary>
    public Dictionary<string, string> Roles { get; set; } = [];

    /// <summary>
    /// What the extension methods of a hosted type are for the operators of the language (`[TqGetter]`, `[TqIndexer]`, `[TqSliceOverload]`):
    /// `Getter`, `Indexer` or `Slice`, by the name of the method.
    /// </summary>
    public Dictionary<string, string> Operators { get; set; } = [];

    public MethodRole OperatorOf(string id) => Operators.TryGetValue(id, out var role) && Enum.TryParse<MethodRole>(role, out var parsed) ? parsed : MethodRole.None;

    /// <summary>The members with weak linkage; any other one links strongly.</summary>
    public List<string> Weak { get; set; } = [];

    /// <summary>
    /// The types and members that Tq does not see: the ones that have no attribute that says what they are in Tq. They are
    /// still in the assembly, because the compiler and the code it generates use some of them.
    /// </summary>
    public List<string> Hidden { get; set; } = [];

    /// <summary>The types that were left out of the final assembly, for who is looking for them.</summary>
    public List<string> Erased { get; set; } = [];

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.Never };

    public string ToJson() => JsonSerializer.Serialize(this, Options);

    public static RuntimeManifest FromJson(string json) =>
        JsonSerializer.Deserialize<RuntimeManifest>(json, Options) ?? throw new InvalidDataException("The manifest of the runtime is empty");

    /// <summary>The methods whose last `out` parameter is the result (`[TqReturnValue]`): in Tq it is a nullable returned by the method.</summary>
    public List<string> OutResults { get; set; } = [];

    /// <summary>
    /// What `[TqType]` said about a type of a signature (`i32`/`u32` for a `System.Int32`/`System.UInt32`): the attribute is gone from the assembly,
    /// so it is here. The key is `Method#0` for a parameter, `Method#return` for the result, and the name of a field or a property.
    /// </summary>
    public Dictionary<string, string> Sized { get; set; } = [];

    public SizedInteger? SizedOf(string id) => Sized.TryGetValue(id, out var kind) && Enum.TryParse<SizedInteger>(kind, out var size) ? size : null;

    private HashSet<string>? _weak, _hidden, _outResults;

    public bool IsWeak(string id) => (_weak ??= [..Weak]).Contains(id);
    public bool IsOutResult(string id) => (_outResults ??= [..OutResults]).Contains(id);
    public bool IsHidden(string id) => (_hidden ??= [..Hidden]).Contains(id);

    /// <summary>The name that the member has in the processed assembly, or null if no member has the role.</summary>
    public string? RoleOf(string role) => Roles.GetValueOrDefault(role);
}

/// <summary>A problem that the preprocessor found in the runtime: it is a bug of the runtime, not of the program being compiled.</summary>
public sealed class RuntimeProcessingException(string message) : Exception(message);
