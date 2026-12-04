using Tqc.Diagnostics;
using Tqc.IR.ProgramMembers;
using Tqc.IR.ProgramMembers.Primitive;
using Tqc.IR.ProgramMembers.Tq;
using Tqc.IR.References;

namespace Tqc.Semantics;

/// <summary>
/// Replaces unresolved names (UnsolvedRef) in the IR with concrete references.
/// A name is looked up as a keyword type first (`i32`, `bool`...; see BuiltinTypes), then in these scopes, outermost to innermost:
///   1. module roots (this module and its direct dependencies)
///   2. wildcard imports (`from X import`); a conflict is only an error when the name is used
///   3. members of every enclosing namespace
///   4. named imports (`from X import { a, b as c }`)
/// </summary>
internal static partial class ReferenceBinder
{
    /// <summary>
    /// Binding runs over the module in three passes: the attributes first, because the members named by `@allowAcessTo`
    /// and `@denyAcessTo` decide who can reach what; then the constants, which can be types; then everything else.
    /// </summary>
    private enum Phase { Attributes, Constants, Bodies }

    public static void BindReferences(TqModule module, IModule view, IModule[] dependencies, DiagnosticBag diagnostics)
    {
        var context = new BindingContext(diagnostics);
        context.PushFrame();

        List<INamespace> roots = [view.RootNamespace, ..dependencies.Select(dependency => dependency.RootNamespace)];
        // The compiler's Std is always there, unless a Std module (already merged with it) is in scope.
        if (roots.All(root => root.Name != CompilerStd.ModuleName)) roots.Add(CompilerStd.Module.RootNamespace);

        // A module name is a path (`Tqc.Build.Toml`): the modules form one tree of namespaces, which do not collide by sharing a prefix.
        foreach (var root in ModuleNamespaces.Build(
                     roots, view.RootNamespace, (message, location) => context.Error(message, location)))
            context.Add(root);

        BindNamespace(context, module.RootNamespace, view.RootNamespace.Name == module.RootNamespace.Name ? view.RootNamespace : null, [], [], Phase.Attributes);
        BindNamespace(context, module.RootNamespace, view.RootNamespace.Name == module.RootNamespace.Name ? view.RootNamespace : null, [], [], Phase.Constants);
        BindNamespace(context, module.RootNamespace, view.RootNamespace.Name == module.RootNamespace.Name ? view.RootNamespace : null, [], [], Phase.Bodies);

        context.PopFrame();
    }

    /// <param name="merged">
    /// The namespace as the module is seen by the others, which has more than the module wrote when something is merged into it (the
    /// `Std` module has what the runtime gives it): the code of the namespace sees all of it. Null if there is none.
    /// </param>
    private static void BindNamespace(BindingContext ctx, TqNamespace namespaceNode, INamespace? merged, List<TqNamespace> path, List<INamespace?> mergedPath, Phase phase)
    {
        path.Add(namespaceNode);
        mergedPath.Add(merged);

        foreach (var fileScope in namespaceNode.FileScopes)
        {
            ctx.Accessor = AccessContext.Of(path);
            BindFileScope(ctx, fileScope, path, mergedPath, phase);
        }

        foreach (var (name, child) in namespaceNode.Namespaces)
            BindNamespace(ctx, child, merged?.TryGetNamespace(name), path, mergedPath, phase);

        path.RemoveAt(path.Count - 1);
        mergedPath.RemoveAt(mergedPath.Count - 1);
    }

    private static void BindFileScope(BindingContext ctx, TqFileScope fileScope, List<TqNamespace> path, List<INamespace?> mergedPath, Phase phase)
    {
        // Imports only see the enclosing namespaces and module roots, so resolve them before pushing the file scopes.
        // They are resolved once: the second phase reuses the first one's result.
        if (!ctx.ImportCache.TryGetValue(fileScope, out var imports))
        {
            List<(string Name, Ref Reference)> star = [];
            List<(string Name, Ref Reference)> explicitList = [];
            foreach (var import in fileScope.Imports)
                ResolveImport(ctx, import, path, explicitList, star);

            imports = (explicitList, star);
            ctx.ImportCache[fileScope] = imports;
        }

        var (explicitImports, starImports) = imports;

        ctx.PushFrame();
        foreach (var (name, reference) in starImports) ctx.Add(name, reference);

        for (var i = 0; i < path.Count; i++)
        {
            ctx.PushFrame();
            foreach (var member in (mergedPath[i] ?? path[i]).GetAllMembers()) ctx.Add(member);
        }

        ctx.PushFrame();
        foreach (var (name, reference) in explicitImports) ctx.Add(name, reference);

        foreach (var member in fileScope.Members.Values)
        {
            switch (phase)
            {
                case Phase.Attributes: BindMemberAttributes(ctx, member); break;

                // A constant can be a type (`const Names = List(string)`), which the types of the other members use: it is bound first.
                case Phase.Constants:
                    if (member is TqField { Type: { } type } constant && IsConstType(type)) BindField(ctx, constant);
                    break;

                default:
                    if (member is TqField { Type: { } declared } && IsConstType(declared)) break;
                    BindMember(ctx, member);
                    break;
            }
        }

        ctx.PopFrame();
        for (var i = 0; i < path.Count; i++) ctx.PopFrame();
        ctx.PopFrame();
    }
}
