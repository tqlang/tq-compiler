using Tqc.IR.ProgramMembers;
using Tqc.IR.ProgramMembers.Tq;

namespace Tqc.Semantics;

/// <summary>
/// Gives each member of a module its visibility, now that the namespace of each one is known.
/// A member with no access attribute is private, except a constructor, which is public. The members named by `@allowAcessTo` and `@denyAcessTo`
/// are only known once names are bound, so the reference binder adds them.
/// Members of a struct or typedef belong to the namespace of the type.
/// </summary>
internal static class AccessAssigner
{
    public static void Assign(TqNamespace root) => AssignNamespace(root, root.Name, root.Name);

    private static void AssignNamespace(TqNamespace namespaceNode, string path, string module)
    {
        foreach (var member in namespaceNode.Members.Values) AssignMember(member, path, module);

        foreach (var (name, child) in namespaceNode.Namespaces) AssignNamespace(child, $"{path}.{name}", module);
    }

    private static void AssignMember(IMember member, string path, string module)
    {
        switch (member)
        {
            case TqFunctionGroup group:
                foreach (var function in group) AssignOne(function, path, module);
                break;

            case TqStruct structure:
                AssignOne(structure, path, module);
                foreach (var inner in structure.Members.Values) AssignMember(inner, path, module);
                foreach (var constructor in structure.Constructors) AssignOne(constructor, path, module, Visibility.Public);
                if (structure.Destructor != null) AssignOne(structure.Destructor, path, module);
                break;

            case TqTypedef typedef:
                AssignOne(typedef, path, module);
                foreach (var inner in typedef.Members.Values)
                {
                    // A case has no access of its own: it is as reachable as the typedef is.
                    if (inner is TqNamedCase named) AssignOne(named, path, module, Visibility.Public);
                    else AssignMember(inner, path, module);
                }
                break;

            case ITqMember tqMember:
                AssignOne(tqMember, path, module);
                break;
        }
    }

    private static void AssignOne(ITqMember member, string path, string module, Visibility defaultVisibility = Visibility.Private)
    {
        var visibility = defaultVisibility;

        foreach (var attribute in member.Attributes.OfType<TqBuiltinAttribute>())
        {
            switch (attribute.Kind)
            {
                case BuiltinAttribute.Public: visibility = Visibility.Public; break;
                case BuiltinAttribute.Internal: visibility = Visibility.Internal; break;
                case BuiltinAttribute.Private: visibility = Visibility.Private; break;
            }
        }

        member.Access = new MemberAccess(visibility, [], [], path) { Module = module };
    }
}
