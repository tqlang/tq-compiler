using Tqc.IR.Nodes;
using Tqc.IR.ProgramMembers;
using Tqc.IR.ProgramMembers.Primitive;
using Tqc.IR.References;

namespace Tqc.Semantics;

/// <summary>Writes types the way the language does, for messages: `i32`, `[]string`.</summary>
internal static class TypeFormatter
{
    public static string Format(ITypeRef? type)
    {
        var types = CompilerStd.Types;

        switch (type)
        {
            case null:
                return "?";

            case ComptimeIntegerTypeRef:
                return "integer_literal";

            case ComptimeDecimalTypeRef:
                return "decimal_literal";

            case NullTypeRef:
                return "null";

            case var _ when types.IsRef(type, out var referred):
                return "*" + Format(referred);

            case var _ when types.IsFailable(type, out var result):
                return "!" + Format(result);

            case var _ when types.IsRange(type, out var counted):
                return $"Range({Format(counted)})";

            case var _ when types.IsNullable(type, out var value):
                return "?" + Format(value);

            case GenericParameterTypeRef generic:
                return generic.Parameter.Name;

            case SliceTypeRef slice:
                return "[]" + Format(slice.Element);

            case ArrayTypeRef array:
                return $"[{array.Length}]{Format(array.Element)}";

            case StructTypeReference { Struct: GenericInstance instance }:
                return FormatInstance(instance);

            case StructTypeReference { Struct: var structure } when structure == types.Bool: return "bool";
            case StructTypeReference { Struct: var structure } when structure == types.Char: return "char";
            case StructTypeReference { Struct: var structure } when structure == types.String: return "string";
            case StructTypeReference { Struct: var structure } when structure == types.Error: return "error";
            case StructTypeReference { Struct: var structure } when structure == types.Void: return "void";
            case StructTypeReference { Struct: var structure } when structure == types.Opaque: return "opaque";
            case StructTypeReference { Struct: var structure } when structure == types.AnyType: return "anytype";
            case StructTypeReference { Struct: var structure } when structure == types.Type: return "type";

            case StructTypeReference { Struct: var structure }:
                return structure.Name;

            default:
                return type.ToString() ?? "?";
        }
    }

    private static string FormatInstance(GenericInstance instance)
    {
        var type = new StructTypeReference(instance);

        if (ConversionRules.TryInteger(type, out var signed, out var bits)) return $"{(signed ? "i" : "u")}{bits}";
        if (ConversionRules.TryNatural(type, out signed)) return signed ? "int" : "uint";
        if (ConversionRules.TryNative(type, out signed)) return signed ? "iptr" : "uptr";
        if (ConversionRules.TryFloat(type, out bits)) return $"f{bits}";

        // `*T`, `!T` and `?T` stay in their short form even when the argument is not a type that is known yet (`Ref(T)` is how
        // the compiler keeps them, not how they are written).
        var types = CompilerStd.Types;
        if (instance.Arguments is [var only])
        {
            var argument = FormatArgument(only);
            if (ReferenceEquals(instance.Definition, types.Ref)) return "*" + argument;
            if (ReferenceEquals(instance.Definition, types.Failable)) return "!" + argument;
            if (ReferenceEquals(instance.Definition, types.Nullable)) return "?" + argument;
        }

        return $"{instance.Definition.Name}({string.Join(", ", instance.Arguments.Select(FormatArgument))})";
    }

    /// <summary>An argument of a generic instance: a type is written as such, a value as its value.</summary>
    private static string FormatArgument(IrExpression argument)
    {
        if (TypeExpressions.Raw(argument) is { } type) return Format(type);

        return argument switch
        {
            IrComptimeInt integer => integer.BigInteger.ToString(System.Globalization.CultureInfo.InvariantCulture),
            IrComptimeBool boolean => boolean.Value ? "true" : "false",
            IrStringConstant text => $"\"{text.Value}\"",
            IrSliceTypeModifier slice => "[]" + FormatArgument(slice.subtype),
            IrArrayTypeModifier array => $"[{FormatArgument(array.Length)}]{FormatArgument(array.subtype)}",
            IrReference { Reference: UnsolvedRef { Value: var written } } => written,
            IrReference { Reference: TypeMetaReference { Type: var referred } } => referred.Name,
            IrReference reference => reference.Reference.ToString() ?? "?",
            IrAccess access => FormatArgument(access.access),
            IrCall call => $"{FormatArgument(call.callee)}({string.Join(", ", call.ArgumentsList.arguments.Select(FormatArgument))})",
            _ => "?",
        };
    }
}
