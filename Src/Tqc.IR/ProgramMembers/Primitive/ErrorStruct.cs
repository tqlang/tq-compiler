namespace Tqc.IR.ProgramMembers.Primitive;

/// <summary>
/// `error`: what every error extends, and what `throw` takes. It is handled by reference, so a struct that extends it is
/// too, and only what extends it can be created.
/// </summary>
public sealed class ErrorStruct() : PrimitiveStruct("Error"), IObjectType
{
    public bool IsAbstract => true;
    public bool IsInterface => false;
    public bool IsFinal => false;
    public bool IsReference => true;
}
