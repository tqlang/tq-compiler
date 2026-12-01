namespace Tq;

/// <summary>`!void`: only the error.</summary>
public struct Failable
{
    public Error? Error;
}

/// <summary>`!T`: the value, or the error.</summary>
public struct Failable<T>
{
    public T Value;
    public Error? Error;
}
