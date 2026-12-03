using System;
using System.Diagnostics.CodeAnalysis;
using Tq.Builtin;

namespace Tq.Std.Process;

[TqNamespace]
public static class ProcessMembers
{
    [TqFunction] public static Slice<string> getProgramArguments() => Environment.GetCommandLineArgs().AsMemory();
    [TqFunction] public static void setExitCode(int code) => Environment.ExitCode = code;
    
    [TqFunction, DoesNotReturn] public static void exit(uint status) => Environment.Exit((int)status);
    [TqFunction, DoesNotReturn] public static void exit(nuint status) => Environment.Exit((int)status);
}
