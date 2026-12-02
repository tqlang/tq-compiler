using System.Collections.Immutable;
using Tqc.IR.ProgramMembers.Tq;

namespace Tqc.IR.ProgramMembers.Primitive;

/// <summary>
/// `Std.Types.Linkage`: what `@linkage` takes. A strong member is the one of its name (the default); a weak member is a default that a
/// strong one of the same name replaces when namespaces are merged. Two strong or two weak members of one name are an error.
/// </summary>
public static class StdLinkage
{
    public const string Strong = "strong";
    public const string Weak = "weak";

    public static readonly TqTypedef Typedef = Build();

    private static TqTypedef Build()
    {
        var access = new MemberAccess(Visibility.Public, [], [], $"{CompilerStd.ModuleName}.Types");
        var cases = new[] { Strong, Weak }.Select(name => new TqNamedCase(name, null, default) { Access = access }).ToList();

        var typedef = new TqTypedef("Linkage", default)
        {
            Access = access,
            Members = cases.ToImmutableDictionary(entry => entry.Name, entry => (IMember)entry),
        };
        foreach (var entry in cases) entry.Typedef = typedef;
        return typedef;
    }
}
