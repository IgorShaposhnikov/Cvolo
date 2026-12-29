using System.Text.Encodings.Web;
using System.Text.Json;

namespace Cvolo.Core.Diagnostics.Serialization;

/// <summary>
/// Canonical JSON serialization for compiler diagnostics. Two options:
/// compact (single-line, for LSP / line-oriented transports) and pretty
/// (indented, for CI logs / human inspection). Ordering of entries is
/// preserved — callers decide sorting.
/// </summary>
public static class DiagnosticSerializer
{
	/// <summary>
	/// Compact JSON serializer options for line-oriented consumers.
	/// </summary>
	private static readonly JsonSerializerOptions _compact = new()
	{
		WriteIndented = false,
		Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
	};

	/// <summary>
	/// Indented JSON serializer options for human-readable output.
	/// </summary>
	private static readonly JsonSerializerOptions _pretty = new()
	{
		WriteIndented = true,
		Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
	};

	/// <summary>
	/// Serializes a report from already-projected entries.
	/// </summary>
	/// <param name="entries">Projected diagnostic entries to include.</param>
	/// <param name="success">Whether the report represents a successful run.</param>
	/// <param name="indented">Whether to emit indented JSON.</param>
	/// <returns>
	/// The serialized JSON report.
	/// </returns>
	public static string ToJson(IReadOnlyList<DiagnosticEntry> entries, bool success, bool indented = false)
	{
		return JsonSerializer.Serialize(
			new DiagnosticReport { Success = success, Diagnostics = entries },
			indented ? _pretty : _compact);
	}

	/// <summary>
	/// Convenience overload: projects the diagnostics and serializes them in one call.
	/// </summary>
	/// <param name="diagnostics">Diagnostics to project and serialize.</param>
	/// <param name="fallbackFile">File path used when a diagnostic has no context.</param>
	/// <param name="success">Whether the report represents a successful run.</param>
	/// <param name="indented">Whether to emit indented JSON.</param>
	/// <returns>
	/// The serialized JSON report.
	/// </returns>
	public static string ToJson(IEnumerable<Diagnostic> diagnostics, string fallbackFile, bool success, bool indented = false)
	{
		var entries = diagnostics
			.Select(d => DiagnosticMapper.ToEntry(d, fallbackFile))
			.ToList();

		return ToJson(entries, success, indented);
	}

	/// <summary>
	/// Convenience overload for the common <see cref="DiagnosticBag"/> case.
	/// </summary>
	/// <param name="bag">Diagnostic bag to serialize.</param>
	/// <param name="fallbackFile">File path used when a diagnostic has no context.</param>
	/// <param name="indented">Whether to emit indented JSON.</param>
	/// <returns>
	/// The serialized JSON report.
	/// </returns>
	public static string ToJson(DiagnosticBag bag, string fallbackFile, bool indented = false)
	{
		return ToJson(bag.Diagnostics, fallbackFile, success: !bag.HasErrors, indented: indented);
	}
}
