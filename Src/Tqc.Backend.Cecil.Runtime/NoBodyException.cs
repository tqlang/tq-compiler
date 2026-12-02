using System;

namespace Tq;

/// <summary>
/// thrown by struct abstract functions
/// </summary>
[TqErase(typeof(NotImplementedException))]
public class NoBodyException : Exception
{
    
}
