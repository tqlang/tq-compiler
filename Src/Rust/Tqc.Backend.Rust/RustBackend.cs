using System.Diagnostics;
using System.Text;
using Tqc.Backend.Rust.Ast;
using Tqc.Backend.Rust.Lowering;
using Tqc.Backend.Rust.Printer;
using Tqc.Core;
using Tqc.Diagnostics;
using Tqc.IR.ProgramMembers;
using Tqc.IR.ProgramMembers.Tq;
using Tqc.IR.Targets;

namespace Tqc.Backend.Rust;

/// <summary>
/// Writes the Tq modules as Rust, in the mode `checked`: safe Rust only (`#![forbid(unsafe_code)]`), so that `rustc` is the one that proves the
/// memory of the program, and what it refuses is shown at the place of the Tq it came from. Each module is a crate; the entry module has the `main`.
/// The plan is in `design/backend-rust.md`.
/// </summary>
public sealed class RustBackend(DiagnosticBag diagnostics)
{
    /// <summary>`int` is `i64` and `iptr` is `isize`: 64 bits.</summary>
    public static TargetAbi Abi { get; } = new(8, [64], [64]);

    private sealed record Written(string Name, bool IsEntry, string Text, Dictionary<int, SourceLocation> Lines);

    private readonly List<Written> _crates = [];

    public void Emit(IModule module, string name, bool isEntry)
    {
        if (module is not TqModule tq) return;

        var crate = new ModuleLowering(tq, name, isEntry, diagnostics).Lower();
        if (diagnostics.HasErrors) return;

        var printed = RsPrinter.Print(crate);
        _crates.Add(new Written(name, isEntry, printed.Text, printed.LineMap));
    }

    /// <summary>
    /// Writes `<c>out/&lt;name&gt;/src/main.rs</c>` (or `lib.rs`) and `Cargo.toml` of each crate, and compiles the entry crate with `rustc`.
    /// The errors of `rustc` are given back as diagnostics at the place of the Tq.
    /// </summary>
    public void Write(string outDirectory, bool compile = true)
    {
        Directory.CreateDirectory(outDirectory);

        foreach (var crate in _crates)
        {
            var directory = Path.Combine(outDirectory, crate.Name, "src");
            Directory.CreateDirectory(directory);
            var file = Path.Combine(directory, crate.IsEntry ? "main.rs" : "lib.rs");
            File.WriteAllText(file, crate.Text);
            File.WriteAllText(Path.Combine(outDirectory, crate.Name, "Cargo.toml"), CargoToml(crate));

            if (compile && crate.IsEntry) Compile(crate, file, outDirectory);
        }
    }

    private static string CargoToml(Written crate) => $"""
        [package]
        name = "{crate.Name.ToLowerInvariant()}"
        version = "0.1.0"
        edition = "2024"

        [profile.dev]
        overflow-checks = true

        [profile.release]
        overflow-checks = true
        """;

    private void Compile(Written crate, string file, string outDirectory)
    {
        var binary = Path.Combine(outDirectory, crate.Name.ToLowerInvariant());
        var start = new ProcessStartInfo("rustc")
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            ArgumentList =
            {
                "--edition", "2024", "--crate-name", crate.Name.ToLowerInvariant(), "-C", "overflow-checks=on",
                "--error-format=json", "-o", binary, file,
            },
        };

        Process? process;
        try { process = Process.Start(start); }
        catch (System.ComponentModel.Win32Exception)
        {
            diagnostics.ReportError(new RustBackendError("`rustc` was not found: the Rust was written, but not compiled"));
            return;
        }

        using (process)
        {
            var errors = process!.StandardError.ReadToEnd();
            process.WaitForExit();
            foreach (var line in errors.Split('\n', StringSplitOptions.RemoveEmptyEntries)) Report(line, crate);
        }
    }

    /// <summary>One message of `rustc` (a JSON object by line): an error is reported at the line of the Tq that wrote the line of Rust.</summary>
    private void Report(string json, Written crate)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(json);
            var root = document.RootElement;
            if (!root.TryGetProperty("level", out var level) || level.GetString() is not ("error" or "error: internal compiler error")) return;

            var message = root.GetProperty("message").GetString() ?? "";
            var code = root.TryGetProperty("code", out var codeElement) && codeElement.ValueKind == System.Text.Json.JsonValueKind.Object
                ? codeElement.GetProperty("code").GetString()
                : null;

            SourceLocation? location = null;
            if (root.TryGetProperty("spans", out var spans))
                foreach (var span in spans.EnumerateArray())
                {
                    if (!span.GetProperty("is_primary").GetBoolean()) continue;
                    var line = span.GetProperty("line_start").GetInt32();
                    // The place of the closest statement that came from the Tq, going up from the line.
                    for (var candidate = line; candidate >= 1 && location == null; candidate--)
                        if (crate.Lines.TryGetValue(candidate, out var origin)) location = origin;
                    break;
                }

            diagnostics.ReportError(new RustBackendError($"rustc{(code != null ? $" {code}" : "")}: {message}", location));
        }
        catch (System.Text.Json.JsonException)
        {
            // Not a message in JSON: text of the compiler (the summary of the errors, for example).
        }
    }
}
