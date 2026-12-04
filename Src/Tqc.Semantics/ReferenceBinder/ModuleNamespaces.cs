using Tqc.Core;
using Tqc.IR.ProgramMembers;
using Tqc.IR.ProgramMembers.Tq;

namespace Tqc.Semantics;

/// <summary>
/// The name of a module is a path: `Tqc.Build.Toml` is the namespace `Toml` inside `Build`, inside `Tqc`.
/// The modules in scope are put together by those paths into one tree, so `Tqc`, `Tqc.Syntax` and `Tqc.Build`
/// do not collide: `Tqc` is one namespace, with what the module `Tqc` declares and the namespaces `Syntax` and `Build`.
/// </summary>
internal static class ModuleNamespaces
{
    /// <summary>What one module has at a place of the tree.</summary>
    private sealed record Part(INamespace Namespace, string Module, bool Current);

    /// <summary>A place of the tree made by the dots of the module names, before the namespaces inside the modules.</summary>
    private sealed class Node
    {
        public readonly List<Part> Parts = [];
        public readonly Dictionary<string, Node> Children = [];
    }

    /// <summary>The namespaces of the top of the tree, by name; `current` is the module being compiled, the one that gets the errors.</summary>
    public static IReadOnlyList<INamespace> Build(
        IEnumerable<INamespace> roots, INamespace current, Action<string, SourceLocation> error)
    {
        var top = new Node();
        foreach (var root in roots)
        {
            var node = top;
            foreach (var segment in root.Name.Split('.'))
            {
                if (!node.Children.TryGetValue(segment, out var child)) node.Children[segment] = child = new Node();
                node = child;
            }

            node.Parts.Add(new Part(root, root.Name, ReferenceEquals(root, current)));
        }

        var result = new List<INamespace>();
        foreach (var (name, node) in top.Children)
        {
            var merged = new MergedNamespace(name, node, [], error);
            merged.Validate();
            result.Add(merged);
        }

        return result;
    }

    private sealed class MergedNamespace(string name, Node node, List<Part> parts, Action<string, SourceLocation> error) : INamespace
    {
        private readonly Dictionary<string, MergedNamespace> _children = [];

        private IEnumerable<Part> AllParts => node.Parts.Concat(parts);

        public string Name => name;

        public INamespace? TryGetNamespace(string namespaceName) => Child(namespaceName);

        public IMember? TryGetMember(string memberName)
        {
            foreach (var part in AllParts)
            {
                var found = part.Namespace.TryGetMember(memberName);
                if (found != null && !IsNamespaceOf(part.Namespace, found)) return found;
            }

            return Child(memberName);
        }

        public IMember[] GetAllMembers()
        {
            List<IMember> members = [];
            HashSet<string> namespaces = [];

            foreach (var part in AllParts)
            foreach (var member in part.Namespace.GetAllMembers())
            {
                if (IsNamespaceOf(part.Namespace, member)) namespaces.Add(member.Name);
                else members.Add(member);
            }

            foreach (var child in node.Children.Keys) namespaces.Add(child);
            foreach (var child in namespaces) members.Add(Child(child)!);

            return [..members];
        }

        /// <summary>The namespace `childName` of the tree here: what the modules declare under it and the places that module names make.</summary>
        private MergedNamespace? Child(string childName)
        {
            if (_children.TryGetValue(childName, out var cached)) return cached;

            List<Part> inside = [];
            foreach (var part in AllParts)
            {
                // A module namespace of a Tq module and the types of a .NET one: only namespaces make a tree.
                var child = part.Namespace.TryGetNamespace(childName);
                if (child != null) inside.Add(part with { Namespace = child });
            }

            var hasNode = node.Children.TryGetValue(childName, out var childNode);
            if (inside.Count == 0 && !hasNode) return null;

            return _children[childName] = new MergedNamespace(childName, childNode ?? new Node(), inside, error);
        }

        /// <summary>Reports what two modules declare with the same name in the same namespace; the namespaces are merged, so they are not that.</summary>
        public void Validate()
        {
            var all = AllParts.ToList();
            if (all.Count > 1 || (all.Count == 1 && node.Children.Count > 0)) ReportCollisions(all);

            // Only where more than one module has something can there be a collision, so only there is it followed.
            Dictionary<string, int> sources = [];
            foreach (var part in all)
            foreach (var member in NamespacesOf(part.Namespace))
                sources[member.Name] = sources.GetValueOrDefault(member.Name) + 1;
            foreach (var child in node.Children.Keys) sources[child] = sources.GetValueOrDefault(child) + 1;

            foreach (var (childName, count) in sources)
                if (count > 1) Child(childName)?.Validate();

            // Nodes made by the dots have no part of their own to compare, but their children may.
            foreach (var childName in node.Children.Keys)
                if (sources[childName] == 1) Child(childName)?.Validate();
        }

        private void ReportCollisions(List<Part> all)
        {
            Dictionary<string, (IMember Member, Part Part)> seen = [];

            foreach (var part in all)
            foreach (var member in part.Namespace.GetAllMembers())
            {
                if (IsNamespaceOf(part.Namespace, member)) continue;

                if (!seen.TryGetValue(member.Name, out var first))
                {
                    seen[member.Name] = (member, part);
                    continue;
                }

                Report(member, part, first.Member, first.Part);
            }

            // A namespace of one module with the name of a member of another.
            foreach (var part in all)
            foreach (var @namespace in NamespacesOf(part.Namespace))
                if (seen.TryGetValue(@namespace.Name, out var member))
                    Report(member.Member, member.Part, @namespace, part);

            foreach (var child in node.Children.Keys)
                if (seen.TryGetValue(child, out var member) && member.Part.Current && LocationOf(member.Member) is { } at)
                    error($"'{member.Member.Name}' is declared in the module '{member.Part.Module}', but '{name}.{child}' is also the name of a module or namespace",
                        at);
        }

        private void Report(IMember member, Part part, IMember other, Part otherPart)
        {
            if (!part.Current && !otherPart.Current) return;

            // Where the code of the module being compiled is, if the member is in it.
            var (here, there) = part.Current ? (member, other) : (other, member);
            var (hereModule, thereModule) = part.Current ? (part.Module, otherPart.Module) : (otherPart.Module, part.Module);

            if (LocationOf(here) is not { } location) return;
            error($"'{here.Name}' is declared in the module '{hereModule}' and in the module '{thereModule}', in the same namespace '{name}'" +
                  (LocationOf(there) is { } other2 ? $" (the other one is at {other2.filePath})" : ""), location);
        }

        /// <summary>Whether `member` is one of the namespaces of `owner`; a .NET static class also acts as one, but it is a member.</summary>
        private static bool IsNamespaceOf(INamespace owner, IMember member) => ReferenceEquals(owner.TryGetNamespace(member.Name), member);

        private static IEnumerable<IMember> NamespacesOf(INamespace owner) =>
            owner.GetAllMembers().Where(member => IsNamespaceOf(owner, member));

        private static SourceLocation? LocationOf(IMember member) => member switch
        {
            TqFunctionGroup group => group.FirstOrDefault()?.SourceLocation,
            TqFunction function => function.SourceLocation,
            TqStruct structure => structure.SourceLocation,
            TqField field => field.SourceLocation,
            TqProperty property => property.SourceLocation,
            TqTypedef typedef => typedef.SourceLocation,
            _ => null,
        };

        public override string ToString() => $"namespace {Name}";
    }
}
