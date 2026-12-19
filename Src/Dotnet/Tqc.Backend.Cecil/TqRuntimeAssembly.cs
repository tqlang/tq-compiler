using Mono.Cecil;
using Tqc.Dotnet.Runtime;

namespace Tqc.Backend.Cecil;

/// <summary>
/// Finds what a module refers to in `Tq.Runtime` in the copy the build has, which is not written yet while the code is
/// emitted; anything else, as Cecil does.
/// </summary>
internal sealed class RuntimeResolver(CecilBackend backend) : DefaultAssemblyResolver
{
    public override AssemblyDefinition Resolve(AssemblyNameReference name) =>
        name.Name == TqRuntimeAssembly.Name ? backend.Runtime.Assembly : base.Resolve(name);
}

/// <summary>
/// `Tq.Runtime.dll`. What does not depend on the code being compiled is written in C# (the `Tq.Runtime` project) and
/// built with the compiler, which has it next to itself. A build reads a copy of it, adds the helpers of `Tq.Ops` that
/// its code needs, and writes the result to its output directory. The file of the compiler is never changed.
/// </summary>
internal sealed class TqRuntimeAssembly
{
    public const string Name = "Tq.Runtime";

    public AssemblyDefinition Assembly { get; }
    public TypeDefinition Failable { get; }
    public TypeDefinition FailableOf { get; }

    /// <summary>`Tq.Error`: what `error` is.</summary>
    public TypeDefinition Error { get; }

    /// <summary>`Tq.Slice&lt;T&gt;`: what `[]T` is.</summary>
    public TypeDefinition Slice { get; }

    /// <summary>`Tq.Range&lt;T&gt;`: what `Range(T)` is.</summary>
    public TypeDefinition Range { get; }

    /// <summary>`Tq.UnsafeOps`: what `Std.Memory.Unsafe` needs more than instructions (`sliceFromPtr`, `alignOf`).</summary>
    public TypeDefinition Unsafe { get; }

    /// <summary>`UnsafeOps.At&lt;T&gt;(T*, int, int)`: the `ref T` of an element of memory whose length is known.</summary>
    public MethodDefinition UnsafeAt { get; }
    public MethodDefinition DisposeElements { get; }
    public MethodDefinition DisposeBlock { get; }
    
    // The methods of `TqFormatter` that give the text of a value of an interpolated string.
    public MethodDefinition FormatterFormatObject { get; }
    public MethodDefinition FormatterFormatBool { get; }
    public MethodDefinition FormatterFormatNullableBool { get; }
    public MethodDefinition FormatterFormatArray { get; }
    public MethodDefinition FormatterFormatValue { get; }
    public MethodDefinition FormatterFormatFormattable { get; }
    public MethodDefinition FormatterFormatValueSpec { get; }
    public MethodDefinition FormatterFormatArraySpec { get; }
    /// <summary>`FormatSpec.Make` and `FormatSpec.WithItems`: how the compiler writes the format of an interpolation.</summary>
    public MethodDefinition FormatSpecMake { get; }
    public MethodDefinition FormatSpecWithItems { get; }
    /// <summary>The formatters of the slices (and the like) that take a format, by the name of the generic type they take.</summary>
    public Dictionary<string, MethodDefinition> FormatterSpecMethods { get; } = [];

    /// <summary>`Format&lt;T&gt;` of the slices, by the generic type it takes (`System.Memory`1`...).</summary>
    public Dictionary<string, MethodDefinition> FormatterMethods { get; } = [];

    /// <summary>`Tq.Ops`, with the generic helpers of the operators of integers.</summary>
    public TypeDefinition Ops { get; }

    public TqRuntimeAssembly(ProcessedRuntime processed)
    {
        // In memory: the file stays free, and each build starts from the processed assembly as it was made.
        Assembly = AssemblyDefinition.ReadAssembly(new MemoryStream(processed.Assembly), new ReaderParameters { InMemory = true });
        Manifest = processed.Manifest;

        Failable   = RoleType(TqRoleName.Failable);
        FailableOf = RoleType(TqRoleName.FailableOf);
        Error      = RoleType(TqRoleName.Error);
        Slice      = RoleType(TqRoleName.Slice);
        Range      = RoleType(TqRoleName.Range);
        Ops        = RoleType(TqRoleName.Ops);

        DisposeElements = RoleMethod(TqRoleName.DisposeElements);
        DisposeBlock = RoleMethod(TqRoleName.DisposeBlock);
        UnsafeAt = RoleMethod(TqRoleName.ElementAt);
        Unsafe = UnsafeAt.DeclaringType;

        var formatter = RoleType(TqRoleName.Formatter);
        FormatterFormatObject = RoleMethod(TqRoleName.FormatObject);
        FormatterFormatBool = RoleMethod(TqRoleName.FormatBool);
        FormatterFormatNullableBool = RoleMethod(TqRoleName.FormatNullableBool);
        FormatterFormatArray = RoleMethod(TqRoleName.FormatArray);
        FormatterFormatValue = RoleMethod(TqRoleName.FormatValue);
        FormatterFormatFormattable = RoleMethod(TqRoleName.FormatFormattable);
        FormatterFormatValueSpec = RoleMethod(TqRoleName.FormatValueSpec);
        FormatterFormatArraySpec = RoleMethod(TqRoleName.FormatArraySpec);

        var formatSpec = Assembly.MainModule.GetTypes().First(type => type.Name == "FormatSpec" && type.Namespace == "Tq.Std.Fmt");
        FormatSpecMake = formatSpec.Methods.First(method => method.Name == "Make");
        FormatSpecWithItems = formatSpec.Methods.First(method => method.Name == "WithItems");

        foreach (var method in formatter.Methods)
        {
            if (method is { Name: "Format", IsStatic: true, Parameters.Count: 1 }
                && method.Parameters[0].ParameterType is GenericInstanceType { HasGenericArguments: true } parameter
                && parameter.GenericArguments[0].IsGenericParameter)
                FormatterMethods[parameter.ElementType.FullName] = method;

            if (method is { Name: "Format", IsStatic: true, Parameters.Count: 2 }
                && method.Parameters[1].ParameterType.Name == "FormatSpec"
                && method.Parameters[0].ParameterType is GenericInstanceType { HasGenericArguments: true } specParameter
                && specParameter.GenericArguments[0].IsGenericParameter)
                FormatterSpecMethods[specParameter.ElementType.FullName] = method;
        }
    }

    /// <summary>What the processed assembly knows of its members: the roles, the linkage, what Tq does not see.</summary>
    public RuntimeManifest Manifest { get; }

    // The names of the types by what they are for, so that the code that emits does not have the name of any of them.
    public string FailableName => Failable.FullName;
    public string FailableOfName => FailableOf.FullName;
    public string SliceName => Slice.FullName;
    public string RangeName => Range.FullName;

    private TypeDefinition RoleType(string role)
    {
        var name = Manifest.RoleOf(role) ?? throw new BackendError($"No type of '{Name}' has the role '{role}'");
        return Assembly.MainModule.GetType(name) ?? throw new BackendError($"The type '{name}' (role '{role}') was not found in '{Name}'");
    }

    private MethodDefinition RoleMethod(string role)
    {
        var name = Manifest.RoleOf(role) ?? throw new BackendError($"No method of '{Name}' has the role '{role}'");
        return Assembly.MainModule.GetTypes().SelectMany(type => type.Methods).FirstOrDefault(method => method.FullName == name)
               ?? throw new BackendError($"The method '{name}' (role '{role}') was not found in '{Name}'");
    }
}

/// <summary>The names of <c>Tq.TqRoleKind</c>, which is not in the final assembly.</summary>
internal static class TqRoleName
{
    public const string Failable = nameof(Failable), FailableOf = nameof(FailableOf), Error = nameof(Error), Slice = nameof(Slice),
        Range = nameof(Range), Ops = nameof(Ops), Formatter = nameof(Formatter), FormatObject = nameof(FormatObject),
        FormatBool = nameof(FormatBool), FormatNullableBool = nameof(FormatNullableBool), FormatArray = nameof(FormatArray),
        FormatValue = nameof(FormatValue), FormatFormattable = nameof(FormatFormattable), FormatValueSpec = nameof(FormatValueSpec), FormatArraySpec = nameof(FormatArraySpec), ElementAt = nameof(ElementAt), DisposeElements = nameof(DisposeElements), DisposeBlock = nameof(DisposeBlock);
}
