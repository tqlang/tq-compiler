using System.Diagnostics.CodeAnalysis;

namespace Tq.Builtin;

/// <summary>`!void`: only the error.</summary>
[TqRole(TqRoleKind.Failable)]
public struct Failable
{
    public Error? Error;
    
    public bool Catch([NotNullWhen(true)] out Error? error)
    {
        if (Error != null)
        {
            error = Error;
            return false;
        }
        
        error = null!;
        return true;
    }
}

/// <summary>`!T`: the value, or the error.</summary>
[TqRole(TqRoleKind.FailableOf)]
public struct Failable<T>
{
    public T Value;
    public Error? Error;

    public bool Catch(out T value, [NotNullWhen(true)] out Error? error)
    {
        if (Error != null)
        {
            value = default!;
            error = Error;
            return false;
        }

        value = Value;
        error = null!;
        return true;
    }
}
