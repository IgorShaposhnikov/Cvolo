namespace Cvolo.Core.Diagnostics.Reporters;

/// <summary>
/// Machine-readable reporter for line-oriented adapters (efm-langserver with
/// the errorformat <c>%f:%l:%c: %m</c>).
///
/// Contract:
///   * one diagnostic per line, always on stdout;
///   * no ANSI, no banners, no verbose chatter;
///   * paths use forward slashes (editor / LSP friendly);
///   * positions are 1-based (vim's %l/%c convention).
/// </summary>
public sealed class MachineDiagnosticReporter : IDiagnosticReporter
{
	/// <summary>
	/// Claims stdout exclusively for machine-readable lines.
	/// </summary>
	public bool Exclusive => true;

	/// <summary>
	/// Writes all diagnostics as machine-readable lines.
	/// </summary>
	/// <param name="diagnostics">Diagnostics to report as errors.</param>
	/// <param name="headerWhenNoId">Fallback header label ignored by the machine format.</param>
	public void ReportErrors(IReadOnlyList<Diagnostic> diagnostics, string headerWhenNoId)
	{
		WriteLines(diagnostics);
	}

	/// <summary>
	/// Writes unsuppressed warnings as machine-readable lines.
	/// </summary>
	/// <param name="diagnostics">Warnings to filter and report.</param>
	/// <param name="suppressedIds">Identifiers excluded from the output.</param>
	public void ReportWarnings(IReadOnlyList<Diagnostic> diagnostics, HashSet<string>? suppressedIds)
	{
		WriteLines(diagnostics.Where(d => d.Id is null || suppressedIds?.Contains(d.Id) != true));
	}

	/// <summary>
	/// Writes one synthetic diagnostic on the first source position.
	/// </summary>
	/// <param name="id">Optional diagnostic identifier.</param>
	/// <param name="severity">Severity label for the synthetic diagnostic.</param>
	/// <param name="message">Human-readable diagnostic message.</param>
	/// <param name="file">File path associated with the failure.</param>
	public void ReportSynthetic(string? id, string severity, string message, string file)
	{
		var prefix = id is null ? "" : id + ": ";
		Console.Out.WriteLine($"{Normalize(file)}:1:1: {prefix}{message}");
	}

	/// <summary>
	/// Emits nothing when a check completes successfully.
	/// </summary>
	public void ReportCheckSuccess()
	{
	}

	/// <summary>
	/// Formats and writes each diagnostic as a single output line.
	/// </summary>
	/// <param name="diagnostics">Diagnostics to write in enumeration order.</param>
	private static void WriteLines(IEnumerable<Diagnostic> diagnostics)
	{
		foreach (var diag in diagnostics)
		{
			var (line, col) = diag.Context.GetCoordinates(diag.Span.Start);
			var file = Normalize(diag.Context.FilePath);
			var prefix = diag.Id is null ? "" : diag.Id + ": ";
			Console.Out.WriteLine($"{file}:{line}:{col}: {prefix}{diag.Message}");
		}
	}

	/// <summary>
	/// Normalizes a file path to forward slashes.
	/// </summary>
	/// <param name="path">File path to normalize.</param>
	/// <returns>
	/// The path with backslashes replaced by forward slashes.
	/// </returns>
	private static string Normalize(string path)
	{
		return path.Replace('\\', '/');
	}
}
