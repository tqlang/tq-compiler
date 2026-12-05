using Tqc.IR.ProgramMembers;
using Tqc.IR.ProgramMembers.Tq;

namespace Tqc.Semantics;

/// <summary>
/// `@readonly` while the module is checked. Narrowing a path (`if (m.x) { m.f(); m.x.use() }`) needs to know whether `m.f()` writes to `m`,
/// also when `f` is a method of the module being checked, whose body is checked later. So the body of `f` is checked when it is needed (once),
/// and what it does to `this` is found from the checked body. A function that is being checked or evaluated is not known yet (a cycle),
/// and counts as one that writes at that point. The attribute that stays on the function is the one that <see cref="ReadOnlyInference"/> finds after the module.
/// </summary>
internal sealed partial class TypeChecker
{
    /// <summary>Where the code of a function of the module is, and the property whose type its body gives, if it is the getter of a `let x => value`.</summary>
    private sealed record Site(AccessContext Accessor, AccessContext Outer, TqProperty? Inferring);

    private readonly Dictionary<TqFunction, Site> _sites = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<TqFunction> _checkedFunctions = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<TqFunction> _checking = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<TqFunction> _evaluating = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<TqFunction, bool> _readOnly = new(ReferenceEqualityComparer.Instance);
    private HashSet<IField> _globals = [];

    /// <summary>How many times an answer was "not known yet": a `false` that came from it is not kept.</summary>
    private int _cycles;

    private void IndexMethods(TqNamespace namespaceNode, List<TqNamespace> path)
    {
        path.Add(namespaceNode);
        var context = AccessContext.Of(path);

        foreach (var fileScope in namespaceNode.FileScopes)
        foreach (var member in fileScope.Members.Values)
            IndexMember(member, context, context);

        foreach (var child in namespaceNode.Namespaces.Values) IndexMethods(child, path);
        path.RemoveAt(path.Count - 1);
    }

    /// <param name="context">Where the code of the member is (inside its struct or typedef); <paramref name="outer"/> is the same without it.</param>
    private void IndexMember(IMember member, AccessContext context, AccessContext outer)
    {
        switch (member)
        {
            case TqStruct structure:
                foreach (var inner in structure.Members.Values) IndexMember(inner, context.Inside(structure), context);
                break;
            case TqTypedef typedef:
                foreach (var inner in typedef.Members.Values) IndexMember(inner, context.Inside(typedef), context);
                break;
            case TqFunctionGroup group:
                foreach (var function in group) IndexFunction(function, context, outer, null);
                break;
            case TqFunction function:
                IndexFunction(function, context, outer, null);
                break;
            case TqProperty property:
                if (property.GetterFunction != null) IndexFunction(property.GetterFunction, context, outer, property.InfersType ? property : null);
                if (property.SetterFunction != null) IndexFunction(property.SetterFunction, context, outer, null);
                break;
        }
    }

    private void IndexFunction(TqFunction function, AccessContext context, AccessContext outer, TqProperty? inferring)
    {
        if (ReadOnlyInference.IsCandidate(function)) _sites[function] = new Site(context, outer, inferring);
    }

    /// <summary>Whether a function of the module being checked leaves `this` as it is, found from its checked body.</summary>
    private bool EnsureReadOnly(TqFunction function)
    {
        if (_readOnly.TryGetValue(function, out var known)) return known;
        if (_checking.Contains(function) || !_evaluating.Add(function))
        {
            _cycles++;
            return false;
        }

        var before = _cycles;
        var result = false;
        try
        {
            if (EnsureChecked(function)) result = ReadOnlyInference.FirstWrite(function, _globals, IsKnownReadOnly) == null;
            else _cycles++;
        }
        finally { _evaluating.Remove(function); }

        // A `true` holds whatever the functions in the cycle are; a `false` that came from one of them may not.
        if (result || _cycles == before) _readOnly[function] = result;
        return result;
    }

    /// <summary>Checks the body of the function if that was not done; false if it cannot be used now (it is being checked).</summary>
    private bool EnsureChecked(TqFunction function)
    {
        var site = _sites[function];

        if (site.Inferring is { } property)
        {
            // Its body is the value that gives the type of the property.
            if (property.Type == null) WithFreshState(() => { _accessor = site.Outer; InferPropertyType(property); });
            return property.Type != null;
        }

        if (_checking.Contains(function)) return false;
        if (!_checkedFunctions.Contains(function)) WithFreshState(() => { _accessor = site.Accessor; CheckFunction(function); });
        return _checkedFunctions.Contains(function);
    }

    /// <summary>Runs the check of another function in the middle of the check of an expression, with nothing of the expression around it.</summary>
    private void WithFreshState(Action action)
    {
        var (accessor, function, narrowed, taken) = (_accessor, _function, _narrowed, _addressTaken);
        var (silenced, captured, candidate, expected) = (_silenced, _captured, _insideCandidate, _expected);
        var (catchContext, discardedMatch, discardedCatch) = (_catch, _discardedMatch, _discardedCatch);
        var (loops, defer, target) = (_loopDepth, _insideDefer, _targetNext);

        (_silenced, _captured, _insideCandidate, _expected) = (0, null, false, null);
        (_catch, _discardedMatch, _discardedCatch) = (null, null, null);
        (_loopDepth, _insideDefer, _targetNext) = (0, false, false);
        try { action(); }
        finally
        {
            (_accessor, _function, _narrowed, _addressTaken) = (accessor, function, narrowed, taken);
            (_silenced, _captured, _insideCandidate, _expected) = (silenced, captured, candidate, expected);
            (_catch, _discardedMatch, _discardedCatch) = (catchContext, discardedMatch, discardedCatch);
            (_loopDepth, _insideDefer, _targetNext) = (loops, defer, target);
        }
    }
}
