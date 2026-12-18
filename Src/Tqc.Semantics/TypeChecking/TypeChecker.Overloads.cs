using System.Text;
using Tqc.Core;
using Tqc.Dotnet.ModuleBuilder;
using Tqc.Dotnet.ProgramMembers;
using Tqc.IR.Nodes;
using Tqc.IR.ProgramMembers;
using Tqc.IR.ProgramMembers.Primitive;
using Tqc.IR.ProgramMembers.Tq;
using Tqc.IR.References;

namespace Tqc.Semantics;

/// <summary>One function of an overload group, with the types of its parameters (null when unknown).</summary>
internal sealed record Overload(
    IFunction Function,
    IReadOnlyList<ITypeRef?> ParameterTypes,
    IReadOnlyList<IrExpression?> ParameterTypeExpressions,
    int RequiredCount,
    ITypeRef? Return = null)
{
    public bool Accepts(int argumentCount) => argumentCount >= RequiredCount && argumentCount <= ParameterTypes.Count;
}

internal sealed partial class TypeChecker
{
    private sealed record Candidate(Overload Overload, ArgumentMatch[] Matches);

    /// <summary>What the place a call is in does with its value: nothing (a statement), or it has to be of a type.</summary>
    private readonly record struct Expectation(bool Discarded, ITypeRef? Type, bool Tried = false)
    {
        public static Expectation Discard => new(true, null);
        public static Expectation Of(ITypeRef? type) => new(false, type);
    }

    /// <summary>
    /// Set for the call that is about to be visited, by whoever knows what is done with its value; the call takes it first
    /// thing, so that the calls inside its arguments do not see it. It only breaks ties between overloads that take the
    /// arguments equally well: the types of the arguments come first.
    /// </summary>
    private Expectation? _expected;

    private IrExpression VisitExpecting(IrExpression expression, Expectation expectation)
    {
        if (expression is IrCall or IrNew { Type: null }) _expected = expectation;
        // `try f()`: what is said about the value is about what is inside the `!T` that `f` gives.
        else if (expression is IrUnary { Operator: UnaryOperator.Try, Operand: IrCall }) _expected = expectation with { Tried = true };
        // `f() catch { ... }`: the same, as the value of the `catch` is the one inside the `!T`.
        else if (expression is IrCatch { Operand: IrCall }) _expected = expectation with { Tried = true };
        try { return Visit(expression); }
        finally { _expected = null; }
    }

    /// <summary>
    /// Picks the function of the overloads that a call uses and returns the call pointing at it, with the
    /// arguments converted to the parameter types. Null when the call stays unresolved: either no overload
    /// fits (an error was reported) or there is not enough type information yet.
    /// </summary>
    private IrCall? ResolveOverload(IrCall call, string name, List<Overload> overloads, Expectation? expected = null)
    {
        var arguments = call.ArgumentsList.arguments;
        var winner = ChooseOverload(name, "overload", overloads, arguments, call.Location, ReceiverBindings(call.callee), expected);
        if (winner == null) return null;

        RecordArgumentNames(winner.Overload.Function, arguments);
        var function = new FunctionTypeReference(winner.Overload.Function);
        return call with
        {
            callee = call.callee switch
            {
                IrAccess access => RecordedAccess(access, function),
                _ => RecordedReference(call.callee.Location, function),
            },
            ArgumentsList = call.ArgumentsList with { arguments = ConvertArguments(arguments, winner) },
        };
    }

    /// <summary>What the editor shows before each argument: the name of the parameter it goes to. Not the types of a generic function, which are not arguments of a call.</summary>
    private static void RecordArgumentNames(IFunction function, IrExpression[] arguments)
    {
        if (ReferenceRecorder.Current == null) return;

        IReadOnlyList<string> names = function switch
        {
            TqFunction tq => [..tq.Parameters.Select(parameter => parameter.Name)],
            DotnetMethod { IsExtension: false } dotnet =>
                [..dotnet.TypeParameters.Select(parameter => parameter.Name), ..dotnet.Reference.Parameters.Select(parameter => parameter.Name)],
            _ => [],
        };

        var types = FunctionSignature.Of(function)?.Parameters;
        for (var i = 0; i < arguments.Length && i < names.Count; i++)
        {
            if (types != null && i < types.Count && types[i] is StructTypeReference { Struct: var kind } && ReferenceEquals(kind, CompilerStd.Types.Type)) continue;
            if (names[i].Length > 0) ReferenceRecorder.RecordArgumentName(arguments[i].Location, names[i]);
        }
    }

    /// <summary>The name of a call, now the overload that was chosen: what the editor shows for it, instead of all of them.</summary>
    private static IrReference RecordedReference(SourceLocation location, FunctionTypeReference function)
    {
        var name = NameOf(location, function);
        ReferenceRecorder.Record(name, function);
        RecordSignature(name, function.Function);
        return new IrReference(location, function);
    }

    /// <summary>
    /// The place of the name alone. A call through a namespace (`Test.assert(..)`) has the whole `Test.assert` as its callee, but what the
    /// binder recorded for the group is the name: the choice must be recorded at the same place to replace it.
    /// </summary>
    private static SourceLocation NameOf(SourceLocation location, FunctionTypeReference function)
    {
        var span = location.span;
        var length = function.Function.Name.Length;
        return span.LineStart == span.LineEnd && length > 0 && span.ColEnd - span.ColStart > length
            ? location with { span = span with { ColStart = span.ColEnd - length } }
            : location;
    }

    /// <summary>What the editor says of a function that is not written in the source: `(method) static name(string value) i32`.</summary>
    private static void RecordSignature(SourceLocation name, IFunction function)
    {
        if (ReferenceRecorder.Current == null || function is TqFunction || DescribeFunction(function) is not { } text) return;
        ReferenceRecorder.RecordSignature(name, text);
    }

    private static string? DescribeFunction(IFunction function)
    {
        var signature = FunctionSignature.Of(function);
        if (signature == null) return null;

        IReadOnlyList<string> names = function switch
        {
            TqFunction tq => [..tq.Parameters.Select(parameter => parameter.Name)],
            DotnetMethod dotnet => [..dotnet.TypeParameters.Select(parameter => parameter.Name), ..dotnet.Reference.Parameters.Select(parameter => parameter.Name)],
            _ => [],
        };

        var parameters = string.Join(", ", signature.Parameters.Select((type, i) =>
            i < names.Count && names[i].Length > 0 ? $"{TypeFormatter.Format(type)} {names[i]}" : TypeFormatter.Format(type)));
        var name = function is DotnetMethod { IsConstructor: true } or TqConstructor ? "constructor" : function.Name;
        var isConstructor = function is DotnetMethod { IsConstructor: true } or TqConstructor;
        var kind = isConstructor ? "" : function is IMethod ? "(method) " : "(function) ";
        var returns = function is DotnetMethod { IsConstructor: true } or TqConstructor || signature.Return == null || IsVoid(signature.Return)
            ? "" : " " + TypeFormatter.Format(signature.Return);
        var modifier = function is DotnetMethod { IsStatic: true, IsConstructor: false } ? "static " : "";
        return $"{kind}{modifier}{name}({parameters}){returns}";
    }

    private static bool IsVoid(ITypeRef type) => TypeFormatter.Format(type) == "void";

    private static IrAccess RecordedAccess(IrAccess access, FunctionTypeReference function)
    {
        ReferenceRecorder.Record(access.access.Location, function);
        RecordSignature(access.access.Location, function.Function);
        return access with { access = new IrReference(access.access.Location, function) };
    }

    /// <summary>
    /// Picks the constructor a `new` uses, the same way as for a call. A struct of Tq without constructors
    /// takes no arguments. Null when it stays unresolved: an error was reported, the type is not known well
    /// enough (a generic instance, a .NET struct), or there is not enough type information yet.
    /// </summary>
    private IrNew? ResolveConstructor(IrNew creation)
    {
        if (creation.Type is not IrReference { Reference: TypeMetaReference { Type: IStruct structure } }) return null;

        var arguments = creation.ArgumentsList.arguments;
        List<Overload> constructors;

        // `List(i8)` is created with the constructors of `List`, whose `T` is `i8`.
        var definition = structure is GenericInstance instance ? instance.Definition : structure;

        if (definition is IObjectType { IsAbstract: true } abstractType)
        {
            Error($"'{structure.Name}' is {(abstractType.IsInterface ? (abstractType is TqStruct ? "a protocol" : "an interface") : "abstract")} and cannot be created",
                creation.Location);
            return null;
        }

        switch (definition)
        {
            case TqStruct { Constructors.Count: 0 } tq:
                if (arguments.Length > 0)
                    Error($"'{tq.Name}' declares no constructor, so it is created without arguments", creation.Location);
                return null;

            case TqStruct tq:
                constructors = [..tq.Constructors
                    .Where(constructor => AccessChecker.CanAccess(constructor, _accessor))
                    .Select(ToOverload)];
                break;

            case DotnetClass { Members: { } members } when members.GetValueOrDefault(".ctor") is DotnetMethodGroup group:
                constructors = [..group.Methods.Where(method => method.IsConstructor && IsCallable(method)).Select(ToOverload)];
                break;

            case DotnetStruct { Members: { } members } when members.GetValueOrDefault(".ctor") is DotnetMethodGroup group:
                constructors = [..group.Methods.Where(method => method.IsConstructor && IsCallable(method)).Select(ToOverload)];
                break;

            default:
                return null;
        }

        var winner = ChooseOverload(structure.Name, "constructor", constructors, arguments, creation.Location,
            BindingsOf(new StructTypeReference(structure)));
        if (winner == null) return null;

        RecordArgumentNames(winner.Overload.Function, arguments);
        if (ReferenceRecorder.Current != null && DescribeFunction(winner.Overload.Function) is { } description)
            ReferenceRecorder.RecordConstructor(creation.Type!.Location, description);
        return creation with
        {
            Constructor = winner.Overload.Function,
            ArgumentsList = creation.ArgumentsList with { arguments = ConvertArguments(arguments, winner) },
        };
    }

    /// <summary>The best of the overloads for these arguments; null if none, or if it cannot be told yet.</summary>
    private Candidate? ChooseOverload(
        string name, string noun, List<Overload> overloads, IrExpression[] arguments, SourceLocation location,
        Dictionary<TqParameter, ITypeRef>? receiver = null, Expectation? expected = null)
    {
        var argumentTypes = arguments.Select(TypeOf).ToArray();
        var allOverloads = overloads;
        if (overloads.Count == 0)
        {
            Error($"'{name}' has no {noun} that the namespace '{_accessor.Namespace}' can reach", location);
            return null;
        }

        // A generic function takes its signature from the types the call gives.
        overloads = [..overloads.Select(overload => Specialize(overload, arguments, location, receiver))];

        var byArity = overloads.Where(overload => overload.Accepts(arguments.Length)).ToList();
        if (byArity.Count == 0)
        {
            Error($"No {noun} of '{name}' takes {arguments.Length} argument(s). Candidates:\n{Candidates(name, allOverloads)}", location);
            return null;
        }

        var candidates = new List<Candidate>();
        foreach (var overload in byArity)
        {
            var matches = arguments
                .Select((argument, i) => ConversionRules.ClassifyArgument(
                    argumentTypes[i], argument, overload.ParameterTypes[i], conversions, _accessor))
                .ToArray();

            if (matches.All(match => match.Kind != MatchKind.None)) candidates.Add(new Candidate(overload, matches));
        }

        if (candidates.Count == 0)
        {
            var given = string.Join(", ", argumentTypes.Select(TypeFormatter.Format));
            Error($"No {noun} of '{name}' accepts ({given}). Candidates:\n{Candidates(name, allOverloads)}", location);
            return null;
        }

        if (candidates.Count == 1) return candidates[0];

        // Without all the types the best candidate cannot be told yet; the call stays as it is.
        if (candidates.Any(candidate => candidate.Matches.Any(match => match.Kind == MatchKind.Unknown))) return null;

        var best = candidates.Where(candidate => candidates.All(other => ReferenceEquals(other, candidate) || Dominates(candidate, other))).ToList();
        if (best.Count == 1) return best[0];

        // The arguments do not decide: what is done with the value of the call does. Only candidates that fit the arguments
        // exactly as well as each other are left to it.
        var open = candidates.Where(candidate => !candidates.Any(other => Dominates(other, candidate))).ToList();
        if (expected is { } expectation && open.Count > 1 && open.All(candidate => SameCosts(candidate, open[0])))
        {
            var byReturn = ChooseByReturn(open, expectation);
            if (byReturn.Count == 1) return byReturn[0];
            if (byReturn.Count > 1) open = byReturn;
        }

        ReportAmbiguity(name, noun, open.Count > 1 ? open : candidates, arguments, location, expected);
        return null;
    }

    private static bool SameCosts(Candidate a, Candidate b) =>
        a.Matches.Zip(b.Matches).All(pair => pair.First.Cost == pair.Second.Cost);

    /// <summary>
    /// The candidates whose return type suits what the call is for, the best fit only. A statement that throws the value away
    /// prefers a function that returns nothing; a place that needs a type takes the ones that return it (exactly before with a
    /// conversion), and not the ones that return something else. A return type that is not known fits, but not best.
    /// </summary>
    private List<Candidate> ChooseByReturn(List<Candidate> candidates, Expectation expected)
    {
        var ranked = new List<(Candidate Candidate, int Rank)>();

        foreach (var candidate in candidates)
        {
            var returned = candidate.Overload.Return;

            // After `try` only a `!T` serves, and it counts as its `T`.
            if (expected.Tried && returned != null)
            {
                if (!CompilerStd.Types.IsFailable(returned, out var inside)) continue;
                returned = StructSemantics.ValueTypeOf(inside);
            }

            var isVoid = returned != null && ConversionRules.IsStruct(returned, CompilerStd.Types.Void);

            int? rank;
            // Thrown away: nothing is best, then a `!void`, which has nothing but the error.
            if (expected.Discarded)
                rank = isVoid ? 0
                    : returned != null && CompilerStd.Types.IsFailable(returned, out var failed) && failed != null
                      && ConversionRules.IsStruct(failed, CompilerStd.Types.Void) ? 1 : 2;
            else if (returned == null || expected.Type == null) rank = 1;
            else
            {
                var fit = ConversionRules.Classify(returned, new IrNull(default), expected.Type, conversions, _accessor);
                rank = fit.Kind switch
                {
                    MatchKind.Exact => 0,
                    MatchKind.Convert => 1 + fit.Cost,
                    _ => null,
                };
            }

            if (rank is { } value) ranked.Add((candidate, value));
        }

        if (ranked.Count == 0) return [];
        var lowest = ranked.Min(entry => entry.Rank);
        return [..ranked.Where(entry => entry.Rank == lowest).Select(entry => entry.Candidate)];
    }

    /// <summary>`a` is better when it fits every argument at least as well as `b` and one of them better.</summary>
    private static bool Dominates(Candidate a, Candidate b)
    {
        var better = false;
        for (var i = 0; i < a.Matches.Length; i++)
        {
            if (a.Matches[i].Cost > b.Matches[i].Cost) return false;
            if (a.Matches[i].Cost < b.Matches[i].Cost) better = true;
        }

        // Equal costs: the one that needs fewer conversions between `i32` and `int` (which are the same type on the target) is better.
        return better || a.Matches.Count(match => match.Alias) < b.Matches.Count(match => match.Alias);
    }

    /// <summary>The arguments, each converted to the type of its parameter where that takes a conversion.</summary>
    private IrExpression[] ConvertArguments(IrExpression[] original, Candidate winner)
    {
        var arguments = original.ToArray();

        for (var i = 0; i < arguments.Length; i++)
        {
            arguments[i] = ConvertTo(
                arguments[i], winner.Matches[i], winner.Overload.ParameterTypes[i]!,
                winner.Overload.ParameterTypeExpressions[i]);
        }

        return arguments;
    }

    /// <summary>
    /// The value converted to `type` when that takes a conversion: a call to an `@implicitConvert` function, or an
    /// `IrConvert` (widening, a literal given its size, a reference to what its struct extends).
    /// </summary>
    private IrExpression ConvertTo(IrExpression value, ArgumentMatch match, ITypeRef type, IrExpression? typeExpression)
    {
        if (match.Kind != MatchKind.Convert) return value;

        var location = value.Location;

        // `T` where `?T` or `!T` is asked: the value is brought to `T` and then wrapped.
        if (match.Wraps && (CompilerStd.Types.IsNullable(type, out var wrapped) || CompilerStd.Types.IsFailable(type, out wrapped)))
        {
            var innerMatch = ConversionRules.Classify(TypeOf(value), value, wrapped, conversions, _accessor);
            var inner = ConvertTo(value, innerMatch, wrapped, null);

            typeExpression ??= TypeExpressionOf(type, location);
            if (typeExpression == null) return inner;

            var wrapper = new IrConvert(location, inner, typeExpression);
            types.Set(wrapper, type);
            return wrapper;
        }

        if (value is IrRange range && CompilerStd.Types.IsRange(type, out _))
        {
            var typed = range with { };
            types.Set(typed, type);
            return typed;
        }

        // `null` is not converted: it is the `null` of that `?T`.
        if (value is IrNull)
        {
            var typed = new IrNull(location);
            types.Set(typed, type);
            return typed;
        }

        if (match.Via is { } conversion)
        {
            var conversionCall = new IrCall(
                location,
                new IrReference(location, new FunctionTypeReference(conversion)),
                new IrArgumentsList(location, [value]));
            types.Set(conversionCall, type);
            return conversionCall;
        }

        typeExpression ??= TypeExpressionOf(type, location);
        if (typeExpression == null) return value;

        var converted = new IrConvert(location, value, typeExpression);
        types.Set(converted, type);
        return converted;
    }

    /// <summary>
    /// The value of an assignment, a return, a field or a default, which has to be of `target`: converted when
    /// that is lossless, an error otherwise (`as` converts explicitly). Unknown types are left alone.
    /// </summary>
    private IrExpression Coerce(IrExpression value, ITypeRef? target, IrExpression? targetExpression, string where)
    {
        // The name of a static function where a delegate of .NET is expected: `let *Action a = f`.
        if (DelegateOf(target) is { } delegateInfo && FunctionsNamed(value) != null)
            return FunctionAsDelegate(value, target!, delegateInfo, where) ?? value;

        var valueType = TypeOf(value);
        if (valueType == null || target == null) return value;

        // The arms of a match whose value is a literal take the type that is asked for: `let u8 x = match v { case 1 => 10  default => 0 }`.
        if (value is IrMatch literalMatch && valueType is ComptimeIntegerTypeRef or ComptimeDecimalTypeRef)
        {
            var retyped = literalMatch with
            {
                Arms = [..literalMatch.Arms.Select(arm => arm with
                {
                    Body = arm.Body is IrExpression armValue ? Coerce(armValue, target, null, where) : arm.Body,
                })],
            };
            types.Set(retyped, target);
            return retyped;
        }

        // The same for `c ? 1 : 2`: both branches are literals, and take the type that is asked for.
        if (value is IrConditional literalConditional && valueType is ComptimeIntegerTypeRef or ComptimeDecimalTypeRef)
        {
            var retyped = literalConditional with
            {
                Then = Coerce(literalConditional.Then, target, null, where),
                Else = Coerce(literalConditional.Else, target, null, where),
            };
            types.Set(retyped, target);
            return retyped;
        }

        // A literal takes the type it is given: `let [3]u8 x = [1, 2, 3]` has `u8` elements, and `&[1, 2]` for a `[]u8` too.
        if (target is ArrayTypeRef literalTarget && value is IrArray literal && literal.Elements.Length == literalTarget.Length)
            return RetypeLiteral(literal, literalTarget, where);

        if (target is SliceTypeRef sliceTarget && value is IrAddressOf { Operand: IrArray inner } addressOf)
        {
            var retyped = RetypeLiteral(inner, new ArrayTypeRef(inner.Elements.Length, sliceTarget.Element), where);
            var address = addressOf with { Operand = retyped };
            types.Set(address, target);
            return address;
        }

        var match = ConversionRules.Classify(valueType, value, target, conversions, _accessor);
        if (match.Kind == MatchKind.None)
        {
            var hint = valueType is ComptimeIntegerTypeRef ? "; the literal does not fit or is not an integer type"
                : valueType is NullTypeRef ? "; only a nullable type ('?T') can be null"
                : valueType is StructTypeReference && CompilerStd.Types.IsRef(target, out _) ? "; a pointer is the address of a variable that exists, as `&x`"
                : "; use `as` to convert it";
            Error($"Cannot convert '{TypeFormatter.Format(valueType)}' to '{TypeFormatter.Format(target)}' in {where}{hint}",
                value.Location);
            return value;
        }

        return ConvertTo(value, match, target, targetExpression);
    }

    private IrExpression RetypeLiteral(IrArray literal, ArrayTypeRef target, string where)
    {
        var retyped = literal with { Elements = [..literal.Elements.Select(element => Coerce(element, target.Element, null, where))] };
        types.Set(retyped, target);
        return retyped;
    }

    private void ReportAmbiguity(
        string name, string noun, List<Candidate> candidates, IrExpression[] arguments, SourceLocation location, Expectation? expected = null)
    {
        // Two that only differ in what they return are told apart by what is done with the value.
        var written = candidates.Select(candidate => Signature(name, candidate.Overload)).ToList();
        var sameParameters = written.Distinct().Count() == 1;

        var sb = new StringBuilder();
        sb.AppendLine($"The call to the {noun}s of '{name} is ambiguous between:");
        sb.AppendLine(Candidates(name, candidates));
        
        var hint = sameParameters
                ? " They only differ in what they return, and nothing here says which one is wanted: use the value where its type is known"
                + " (`let T x = ...`, `x = ...`, `return ...`, `... as T`), or call it as a statement to run the one that returns nothing."
            : arguments.Any(argument => argument is IrComptimeInt)
                ? " Give the literal an explicit type, for example `5 as i32`."
                : null;
        
        if (hint != null) sb.AppendLine(hint);
        
        var context = expected switch
        {
            null => "the value is used where no type is asked (an argument or an operand)",
            { Discarded: true } => "the value is thrown away",
            { Type: { } wanted } => $"a '{TypeFormatter.Format(wanted)}' is wanted",
            _ => "the type that is wanted is not known",
        };

        sb.Append("[here: ").Append(context).Append(']');
        
        Error(sb.ToString(), location);
    }

    /// <param name="viaValue">The call goes through a value (`a.f()`): methods of instances, not static ones.</param>
    private List<Overload> OverloadsOf(IFunctionGroup group, bool viaValue)
    {
        var overloads = new List<Overload>();

        switch (group)
        {
            case TqFunctionGroup tqGroup:
                overloads.AddRange(tqGroup
                    .Where(candidate => AccessChecker.CanAccess(candidate, _accessor))
                    .Where(candidate => !viaValue || !candidate.IsStatic)
                    .Select(ToOverload));
                break;

            // The methods that the compiler declares on its types are instance ones.
            case IntrinsicMethodGroup intrinsicGroup:
                if (viaValue) overloads.AddRange(intrinsicGroup.Methods.Select(ToOverload));
                break;

            case DotnetMethodGroup dotnetGroup:
                // Through a type only static methods apply; through a value, only those of instances.
                foreach (var method in dotnetGroup.Methods.Where(method => method.IsStatic != viaValue && !method.IsConstructor && IsCallable(method)))
                    overloads.Add(ToOverload(method));
                break;
        }

        return overloads;
    }

    /// <summary>A type as an expression, to say what an argument is converted to.</summary>
    private static IrExpression? TypeExpressionOf(ITypeRef type, SourceLocation location) => type switch
    {
        // `Ref(Foo)`, `!i32`: applications of a pseudotype are references to their entry in the instance table.
        StructTypeReference { Struct: GenericInstance instance } => new IrReference(location, instance.GetReference()),
        _ => TypeExpressions.Of(type, location),
    };

    /// <summary>
    /// The overload of each function, made once: a call looks at every function of the group, and the signature of each (the types of its
    /// parameters) was worked out again at every call. A function never changes its signature while the code is checked.
    /// </summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IFunction, Overload> OverloadCache = new();

    private static Overload ToOverload(TqFunction function) => OverloadCache.GetValue(function, _ => CreateOverload(function));

    private static Overload CreateOverload(TqFunction function)
    {
        var parameters = function.Parameters;
        return new Overload(
            function,
            FunctionSignature.Of(function)!.Parameters,
            [..parameters.Select(parameter => (IrExpression?)parameter.Type)],
            parameters.Count(parameter => parameter.DefaultValue == null),
            FunctionSignature.Of(function)!.Return);
    }

    /// <summary>
    /// Whether Tq can call a method of .NET. One that takes a type with no equivalent in Tq (`char[]`, `Span<T>`...)
    /// cannot be given any argument, so it is not a candidate: left in, its unknown parameter would match everything
    /// and make a call with several overloads impossible to decide.
    /// </summary>
    private static bool IsCallable(DotnetMethod method) => !method.ParameterTypes.Any(type => type is UnsupportedTypeRef);

    private static Overload ToOverload(IntrinsicMethod method) => OverloadCache.GetValue(method, _ => CreateOverload(method));

    private static Overload CreateOverload(IntrinsicMethod method)
    {
        var signature = FunctionSignature.Of(method)!;
        return new Overload(method, signature.Parameters, [..signature.Parameters.Select(_ => (IrExpression?)null)], signature.Parameters.Count, signature.Return);
    }

    private static Overload ToOverload(DotnetMethod method) => OverloadCache.GetValue(method, _ => CreateOverload(method));

    private static Overload CreateOverload(DotnetMethod method)
    {
        var parameterTypes = FunctionSignature.Of(method)!.Parameters;

        return new Overload(
            method,
            parameterTypes,
            [..parameterTypes.Select(_ => (IrExpression?)null)],
            parameterTypes.Count,
            FunctionSignature.Of(method)!.Return);
    }

    private static string Candidates(string name, List<Candidate> candidates)
    {
        var sb = new StringBuilder();
        foreach (var candidate in candidates) sb.Append(" - ").AppendLine(Signature(name, candidate.Overload));
        sb.Length -= Environment.NewLine.Length;
        return sb.ToString();
    }
    private static string Candidates(string name, List<Overload> overloads)
    {
        var sb = new StringBuilder();
        foreach (var overload in overloads) sb.Append(" - ").AppendLine(Signature(name, overload));
        sb.Length -= Environment.NewLine.Length;
        return sb.ToString();
    }

    private static string Signature(string name, Overload overload, bool withReturn = false) =>
        $"{name}({string.Join(", ", overload.ParameterTypes.Select(TypeFormatter.Format))})"
        + (withReturn ? $" -> {(overload.Return == null ? "?" : TypeFormatter.Format(overload.Return))}" : "");
}
