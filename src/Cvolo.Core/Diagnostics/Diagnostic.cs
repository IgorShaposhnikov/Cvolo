namespace Cvolo.Core.Diagnostics;

/// <summary>
/// Severity categories reported by the compiler.
/// </summary>
public enum DiagnosticSeverity
{
	/// <summary>
	/// A hard compilation error.
	/// </summary>
	Error,

	/// <summary>
	/// A non-fatal compilation warning.
	/// </summary>
	Warning
}

/// <summary>
/// One source-backed compiler diagnostic with a stable identifier.
/// </summary>
/// <param name="context">Compilation context containing the diagnostic source.</param>
/// <param name="span">Source span associated with the diagnostic.</param>
/// <param name="message">Human-readable diagnostic message.</param>
/// <param name="severity">Severity of the diagnostic.</param>
/// <param name="id">Stable diagnostic identifier.</param>
public sealed class Diagnostic(CompilationContext context, TextSpan span, string message, DiagnosticSeverity severity, string id)
{
	/// <summary>
	/// Compilation context containing the diagnostic source.
	/// </summary>
	public CompilationContext Context { get; } = context;

	/// <summary>
	/// Source span associated with the diagnostic.
	/// </summary>
	public TextSpan Span { get; } = span;

	/// <summary>
	/// Human-readable diagnostic message.
	/// </summary>
	public string Message { get; } = message;

	/// <summary>
	/// Severity of the diagnostic.
	/// </summary>
	public DiagnosticSeverity Severity { get; } = severity;

	/// <summary>
	/// Stable family id (e.g. CVL1001) used by --nowarn and [SuppressWarning].
	/// </summary>
	public string Id { get; } = id;

	/// <summary>
	/// Formats the diagnostic as a single line with file path and source span.
	/// </summary>
	/// <returns>
	/// The formatted diagnostic text.
	/// </returns>
	public override string ToString()
	{
		return $"[{Context.FilePath}]: ({Span.Start}-{Span.End}): {Message}";
	}
}
