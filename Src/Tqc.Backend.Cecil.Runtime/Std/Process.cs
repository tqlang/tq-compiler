using System;

namespace Tq.Std.Process;

/// <summary>`Std.Process`: the program that is running.</summary>
[TqNamespace]
public static class ProcessFunctions
{
    [TqFunction("getProgramArguments")]
    public static string[] GetProgramArguments() => Environment.GetCommandLineArgs();

    /// <summary>What the program gives back to who ran it when it ends.</summary>
    [TqFunction("setExitCode")]
    public static void SetExitCode(int code) => Environment.ExitCode = code;

    [TqFunction("exit")]
    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    public static void Exit(nuint status) => Environment.Exit((int)status);
}
