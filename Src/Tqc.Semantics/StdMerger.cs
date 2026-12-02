using Tqc.Core;
using Tqc.Diagnostics;
using Tqc.IR.ProgramMembers;
using Tqc.IR.ProgramMembers.Primitive;
using Tqc.IR.Nodes;
using Tqc.IR.ProgramMembers.Tq;
using Tqc.IR.References;

namespace Tqc.Semantics;

/// <summary>
/// Merges the `Std` module of the project with the one the compiler creates (CompilerStd).
/// Namespaces with the same name are merged recursively; any other name declared on both sides is an error.
/// </summary>
internal static class StdMerger
{
    public static IModule Merge(IModule userStd, DiagnosticBag diagnostics)
    {
        var root = MergeNamespaces(
            CompilerStd.Module.RootNamespace, userStd.RootNamespace, userStd.RootNamespace.Name, diagnostics);
        return new PrimitiveModule(root);
    }

    private static INamespace MergeNamespaces(
        INamespace compiler, INamespace user, string path, DiagnosticBag diagnostics)
    {
        var members = compiler.GetAllMembers().ToDictionary(member => member.Name);

        foreach (var member in user.GetAllMembers())
        {
            if (!members.TryGetValue(member.Name, out var existing))
            {
                members.Add(member.Name, member);
                continue;
            }

            var qualifiedName = $"{path}.{member.Name}";
            if (existing is INamespace compilerChild && member is INamespace userChild)
            {
                members[member.Name] = MergeNamespaces(compilerChild, userChild, qualifiedName, diagnostics);
                continue;
            }

            // Two members of one name: the strong one is the member, and the weak one is the default it replaces.
            var (existingWeak, memberWeak) = (IsWeak(existing), IsWeak(member));
            if (existingWeak != memberWeak)
            {
                if (existingWeak) members[member.Name] = member;
                continue;
            }

            diagnostics.ReportError(new BindingError(
                existingWeak
                    ? $"'{qualifiedName}' is declared weak ('@linkage(Linkage.weak)') on both sides: one of them has to be strong"
                    : $"'{qualifiedName}' is already declared by the compiler and cannot be redeclared",
                LocationOf(member)));
        }

        return new PrimitiveNamespace(user.Name, members.Values) { Original = user };
    }

    /// <summary>
    /// Whether the member has `@linkage(Linkage.weak)`. Namespaces are merged before the names are bound, so the argument is
    /// read as it was written (`Linkage.weak`, or only the last name of it) or, if it is bound, as the case it refers to.
    /// </summary>
    private static bool IsWeak(IMember member)
    {
        var attributes = member switch
        {
            ITqMember tq => tq.Attributes,
            TqFunctionGroup group => group.FirstOrDefault()?.Attributes ?? [],
            _ => [],
        };

        foreach (var attribute in attributes.OfType<TqBuiltinAttribute>().Where(attribute => attribute.Kind == BuiltinAttribute.Linkage))
        {
            var name = attribute.Arguments.FirstOrDefault() switch
            {
                IrAccess { access.Reference: UnsolvedRef unsolved } => unsolved.Value,
                IrReference { Reference: UnsolvedRef unsolved } => unsolved.Value,
                IrReference { Reference: FieldReference { Field: TqNamedCase entry } } => entry.Name,
                _ => null,
            };
            if (name == StdLinkage.Weak) return true;
        }

        return false;
    }

    private static SourceLocation? LocationOf(IMember member) => member switch
    {
        TqStruct structure => structure.SourceLocation,
        TqTypedef typedef => typedef.SourceLocation,
        TqFunction function => function.SourceLocation,
        TqField field => field.SourceLocation,
        TqFunctionGroup group => group.FirstOrDefault()?.SourceLocation,
        _ => null,
    };
}
