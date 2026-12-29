using Cvolo.Core.Diagnostics.Serialization;

namespace Cvolo.Core.Diagnostics.Reporters;

/// <summary>
/// JSON reporter: emits a single machine-readable envelope on stdout per
/// reported batch. Suitable for LSP clients, CI tooling, and editor plugins
/// that consume structured diagnostics. No ANSI, no banners, no verbose
/// chatter — stdout is claimed exclusively.
/// </summary>
public sealed class JsonDiagnosticReporter : IDiagnosticReporter
{
	/// <summary>
	/// Claims stdout exclusively for the JSON report.
	/// </summary>
	public bool Exclusive => true;

	/// <summary>
	/// Emits all diagnostics as one unsuccessful JSON report.
	/// </summary>
	/// <param name="diagnostics">Diagnostics to serialize.</param>
	/// <param name="headerWhenNoId">Fallback header label ignored by the JSON shape.</param>
	public void ReportErrors(IReadOnlyList<Diagnostic> diagnostics, string headerWhenNoId)
	{
		Emit(diagnostics, success: false);
	}

	/// <summary>
	/// Emits the unsuppressed warnings as one successful JSON report.
	/// </summary>
	/// <param name="diagnostics">Warnings to filter and serialize.</param>
	/// <param name="suppressedIds">Identifiers excluded from the report.</param>
	public void ReportWarnings(IReadOnlyList<Diagnostic> diagnostics, HashSet<string>? suppressedIds)
	{
		var filtered = diagnostics
			.Where(d => d.Id is null || suppressedIds?.Contains(d.Id) != true)
			.ToList();
		Emit(filtered, success: true);
	}

	/// <summary>
	/// Emits one synthetic diagnostic as an unsuccessful JSON report.
	/// </summary>
	/// <param name="id">Optional diagnostic identifier.</param>
	/// <param name="severity">Severity label for the synthetic diagnostic.</param>
	/// <param name="message">Human-readable diagnostic message.</param>
	/// <param name="file">File path associated with the failure.</param>
	public void ReportSynthetic(string? id, string severity, string message, string file)
	{
		var entry = DiagnosticMapper.Simple(id, severity, message, file);
		Console.Out.WriteLine(
			DiagnosticSerializer.ToJson([entry], success: false));
	}

	/// <summary>
	/// Emits an empty successful JSON report.
	/// </summary>
	public void ReportCheckSuccess()
	{
		Console.Out.WriteLine(
			DiagnosticSerializer.ToJson([], success: true));
	}

	/// <summary>
	/// Serializes diagnostics and writes the JSON envelope to standard output.
	/// </summary>
	/// <param name="diagnostics">Diagnostics to serialize.</param>
	/// <param name="success">Whether the report represents a successful run.</param>
	private static void Emit(IEnumerable<Diagnostic> diagnostics, bool success)
	{
		Console.Out.WriteLine(
			DiagnosticSerializer.ToJson(diagnostics, fallbackFile: "", success: success));
	}
}
