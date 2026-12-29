using System.Text.Json.Serialization;

namespace Cvolo.Core.Diagnostics.Serialization;

/// <summary>
/// Machine-readable diagnostic shape consumed by tooling (LSP, CI, IDEs).
/// Positions follow the LSP convention: 0-based line, 0-based character.
/// </summary>
public sealed class DiagnosticEntry
{
	/// <summary>
	/// Stable diagnostic identifier, when available.
	/// </summary>
	[JsonPropertyName("id")]
	public string? Id { get; init; }

	/// <summary>
	/// Severity label such as <c>error</c> or <c>warning</c>.
	/// </summary>
	[JsonPropertyName("severity")]
	public string Severity { get; init; } = "error";

	/// <summary>
	/// Human-readable diagnostic message.
	/// </summary>
	[JsonPropertyName("message")]
	public string Message { get; init; } = "";

	/// <summary>
	/// Path of the file containing the diagnostic.
	/// </summary>
	[JsonPropertyName("file")]
	public string File { get; init; } = "";

	/// <summary>
	/// Zero-based source range of the diagnostic.
	/// </summary>
	[JsonPropertyName("range")]
	public DiagnosticRange Range { get; init; } = new();
}

/// <summary>
/// Zero-based source range for one serialized diagnostic.
/// </summary>
public sealed class DiagnosticRange
{
	/// <summary>
	/// Inclusive start position of the range.
	/// </summary>
	[JsonPropertyName("start")]
	public DiagnosticPosition Start { get; init; } = new();

	/// <summary>
	/// Exclusive end position of the range.
	/// </summary>
	[JsonPropertyName("end")]
	public DiagnosticPosition End { get; init; } = new();
}

/// <summary>
/// Zero-based line and character position in a source file.
/// </summary>
public sealed class DiagnosticPosition
{
	/// <summary>
	/// Zero-based line number.
	/// </summary>
	[JsonPropertyName("line")]
	public int Line { get; init; }

	/// <summary>
	/// Zero-based character offset within the line.
	/// </summary>
	[JsonPropertyName("character")]
	public int Character { get; init; }
}

/// <summary>
/// Envelope emitted on stdout for `cvolo check --format json`.
/// </summary>
public sealed class DiagnosticReport
{
	/// <summary>
	/// Whether the reported check completed without errors.
	/// </summary>
	[JsonPropertyName("success")]
	public bool Success { get; init; }

	/// <summary>
	/// Diagnostics included in this report.
	/// </summary>
	[JsonPropertyName("diagnostics")]
	public IReadOnlyList<DiagnosticEntry> Diagnostics { get; init; } = [];
}
