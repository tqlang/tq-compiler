using System;

namespace Tq.Builtin;

/// <summary>
/// Class used for the C# representation, should be discarted in the final assembly
/// Represents `*T` and `&T` operations
/// </summary>
[TqErase, TqLowering(TqLoweringKind.ReferenceType)]
public class Ref<T>
{
    [TqLowering(TqLoweringKind.Dereference)]
    public ref T Derref => throw new InvalidOperationException();
    
    
}

[TqErase]
public static class RefExtensions
{
    [TqLowering(TqLoweringKind.Reference)]
    public static Ref<T> AsRef<T>(this T target) => throw new InvalidOperationException();
}