namespace Tqc.IR.ProgramMembers.Tq;

public enum BuiltinAttribute
{
    // Access
    Public, Internal, Private, AllowAccessTo, DenyAccessTo, Static, DefineGlobal,

    // Object orientation
    RefOnly, Final, Abstract, Interface, ValueOnly, Virtual, Override,

    // Functions
    Inline, NoInline, Comptime, Runtime, CallConv,

    // Overloading
    Getter, Setter, IndexerGet, IndexerSet, ImplicitConvert, ExplicitConvert, OverrideOperator, DefineAttribute, OnSet, InterpolationArgs, InterpolationHandler,

    // Layout
    Packed, Off, Lay, Pad, Union,

    // Linking
    Linkage,
}
