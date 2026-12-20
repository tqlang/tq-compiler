using Tqc.Core;
using Tqc.Diagnostics;

namespace Tqc.Backend.Rust;

/// <summary>Something the IR says that the Rust backend cannot write (yet), or an error that `rustc` found in what it wrote.</summary>
public sealed class RustBackendError(string message, SourceLocation? location = null) : CompilationError(message, location);
