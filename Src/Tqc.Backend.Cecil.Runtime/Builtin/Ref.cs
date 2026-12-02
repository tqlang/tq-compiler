using System;

namespace Tq.Builtin;

/// <summary>
/// Class used for the C# representation, should be discarted in the final assembly
/// Represents `*T` and `&T` operations
/// </summary>
public class Ref<T>
{
    public ref T Derref => throw new InvalidOperationException();
}

public static class RefExtensions
{
    public static Ref<T> AsRef<T>(this T target) => throw new InvalidOperationException();
}