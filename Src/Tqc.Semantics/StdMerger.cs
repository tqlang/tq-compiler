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
    /// <summary>The `Std` the compiler creates, then what the runtime gives it (if it does), then the one of the project.</summary>
    public static IModule Merge(IModule userStd, DiagnosticBag diagnostics, IModule? runtimeStd = null, ISet<string>? weakPaths = null)
    {
        _weakPaths = weakPaths ?? new HashSet<string>();
        var name = userStd.RootNamespace.Name;
        var compiler = runtimeStd is null
            ? CompilerStd.Module.RootNamespace
            : MergeNamespaces(CompilerStd.Module.RootNamespace, runtimeStd.RootNamespace, name, diagnostics);
        var root = MergeNamespaces(compiler, userStd.RootNamespace, name, diagnostics);
        return new PrimitiveModule(root);
    }

    // The members that link weakly and carry no attribute (the ones that come from the runtime), by their path.
    [ThreadStatic] private static ISet<string> _weakPaths = new HashSet<string>();

    /// <summary>
    /// What the runtime declares for a type of the compiler: the functions are called on the type (`char.isDigit(c)`), and the extension methods
    /// are also methods of the values of the type (`text.runeAt(1)`), as the ones of .NET are of the type they extend.
    /// </summary>
    private static IMember ForValuesOfTheType(IMember member) => member is Tqc.Dotnet.ProgramMembers.DotnetMethodGroup group
        ? new Tqc.Dotnet.ProgramMembers.DotnetMethodGroup(group.Name)
        {
            Methods = group.Methods,
            Extensions = [..group.Methods.Where(method => method.IsExtension)],
        }
        : member;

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

            // What the runtime declares in a namespace that is the name of a type of the compiler (`Std.Types.Char`) is a function of that type.
            if (existing is PrimitiveStruct primitive && member is INamespace hosted)
            {
                primitive.Hosted = [..hosted.GetAllMembers().Select(ForValuesOfTheType)];
                continue;
            }

            // Two members of one name: the strong one is the member, and the weak one is the default it replaces.
            var (existingWeak, memberWeak) = (IsWeak(existing, qualifiedName), IsWeak(member, qualifiedName));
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
    private static bool IsWeak(IMember member, string qualifiedName)
    {
        // A member weak by path is weak on the side that does not have the attribute: the runtime's. The other side has its own.
        if (member is not ITqMember && member is not TqFunctionGroup && member is not PrimitiveStruct && _weakPaths.Contains(qualifiedName)) return true;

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
