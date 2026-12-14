using Tqc.Diagnostics;
using Tqc.IR.ProgramMembers;
using Tqc.IR.ProgramMembers.Tq;

namespace Tqc.Semantics;

/// <summary>
/// A case of a typedef has no access of its own, it is as reachable as the typedef is (see <see cref="AccessAssigner"/>):
/// an access modifier on it (`@public`, `@internal`, `@private`) is an error.
/// </summary>
internal static class TypedefCaseAccessChecker
{
    public static void Check(TqNamespace root, DiagnosticBag diagnostics)
    {
        foreach (var member in root.Members.Values) CheckMember(member, diagnostics);
        foreach (var child in root.Namespaces.Values) Check(child, diagnostics);
    }

    private static void CheckMember(IMember member, DiagnosticBag diagnostics)
    {
        switch (member)
        {
            case TqStruct structure:
                foreach (var inner in structure.Members.Values) CheckMember(inner, diagnostics);
                break;

            case TqTypedef typedef:
                foreach (var inner in typedef.Members.Values)
                {
                    if (inner is not TqNamedCase named) { CheckMember(inner, diagnostics); continue; }

                    foreach (var attribute in named.Attributes.OfType<TqBuiltinAttribute>())
                    {
                        if (attribute.Kind is not (BuiltinAttribute.Public or BuiltinAttribute.Internal or BuiltinAttribute.Private)) continue;

                        diagnostics.ReportError(new TypeError(
                            $"The case '{named.Name}' of '{typedef.Name}' cannot have an access modifier: it is as reachable as the typedef",
                            attribute.Location));
                    }
                }
                break;
        }
    }
}
