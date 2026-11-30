using Tqc.IR.ProgramMembers;
using Tqc.IR.ProgramMembers.Primitive;
using Tqc.IR.ProgramMembers.Tq;

namespace Tqc.Semantics;

/// <summary>
/// The members that can follow the `.` at the cursor. The parser reads the member being typed as a marker name
/// (<see cref="Tqc.Syntax.Parser.CompletionMarker"/>); the binder or the type checker, whichever knows what is to the left, lists what
/// it has instead of reporting that the marker is not a member. It is only filled while one is installed in <see cref="Current"/>.
/// </summary>
public sealed class CompletionRecorder
{
    [ThreadStatic] public static CompletionRecorder? Current;

    /// <summary>The members found, by name; null if the cursor was not after a `.` that resolved to something with members.</summary>
    public List<IMember>? Members { get; private set; }

    /// <summary>Whether what is to the left of the `.` is a namespace.</summary>
    public bool OfNamespace { get; private set; }

    internal static bool IsMarker(string name) => name == Tqc.Syntax.Parser.CompletionMarker;

    /// <summary>A namespace to the left: what it has, that the code at hand can reach.</summary>
    internal static void RecordNamespace(INamespace @namespace, AccessContext from)
    {
        if (Current is not { } recorder) return;
        recorder.OfNamespace = true;
        recorder.Members = [.. @namespace.GetAllMembers().Where(member => AccessChecker.CanAccess(member, from))];
    }

    /// <summary>A type (the static members) or a value of that type to the left: its members, and the ones it inherits.</summary>
    internal static void RecordContainer(IMemberContainer container, bool ofValue, AccessContext from)
    {
        if (Current is not { } recorder) return;

        var seen = new HashSet<string>();
        var members = new List<IMember>();
        for (var current = container; current != null; current = current.Base)
            foreach (var member in current.OwnMembers)
            {
                if (ofValue && member is IntrinsicProperty { IsStatic: true }) continue;
                if (!AccessChecker.CanAccess(member, from) || !seen.Add(member.Name)) continue;
                members.Add(member);
            }

        recorder.Members = members;
    }
}
