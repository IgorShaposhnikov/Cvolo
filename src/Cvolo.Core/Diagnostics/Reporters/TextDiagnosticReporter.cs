namespace Cvolo.Core.Diagnostics.Reporters;

/// <summary>
/// Human-readable reporter: ANSI-colored diagnostics on stderr, keeping the
/// original CLI behavior. It does not claim stdout, so verbose chatter stays
/// enabled at the driver level.
/// </summary>
/// <param name="suppressWarnings">Whether warning diagnostics are suppressed.</param>
public sealed class TextDiagnosticReporter(bool suppressWarnings) : IDiagnosticReporter
{
	/// <summary>
	/// Leaves standard output available to the driver.
	/// </summary>
	public bool Exclusive => false;

	/// <summary>
	/// Writes all error diagnostics to standard error.
	/// </summary>
	/// <param name="diagnostics">Diagnostics to report as errors.</param>
	/// <param name="headerWhenNoId">Fallback label used when a diagnostic has no id.</param>
	public void ReportErrors(IReadOnlyList<Diagnostic> diagnostics, string headerWhenNoId)
	{
		foreach (var diag in diagnostics)
		{
			var label = diag.Id is null ? headerWhenNoId : $"Compile Error {diag.Id}";

			foreach (var line in diag.Context.FormatDiagnostic(label, diag.Message, diag.Span))
			{
				Console.Error.WriteLine(line);
			}
		}
	}

	/// <summary>
	/// Writes unsuppressed warning diagnostics to standard error.
	/// </summary>
	/// <param name="diagnostics">Diagnostics to report as warnings.</param>
	/// <param name="suppressedIds">Identifiers excluded from the output.</param>
	public void ReportWarnings(IReadOnlyList<Diagnostic> diagnostics, HashSet<string>? suppressedIds)
	{
		if (suppressWarnings)
		{
			return;
		}

		foreach (var diag in diagnostics)
		{
			if (diag.Id is not null && suppressedIds?.Contains(diag.Id) == true)
			{
				continue;
			}

			var label = diag.Id is null ? "Analysis Warning" : $"Analysis Warning {diag.Id}";

			foreach (var line in diag.Context.FormatDiagnostic(label, diag.Message, diag.Span, compact: true))
			{
				Console.Error.WriteLine(line);
			}
		}
	}

	/// <summary>
	/// Writes one synthetic diagnostic to standard error.
	/// </summary>
	/// <param name="id">Optional diagnostic identifier.</param>
	/// <param name="severity">Severity label for the synthetic diagnostic.</param>
	/// <param name="message">Human-readable diagnostic message.</param>
	/// <param name="file">File path associated with the failure.</param>
	public void ReportSynthetic(string? id, string severity, string message, string file)
	{
		var prefix = severity.Equals("warning", StringComparison.OrdinalIgnoreCase) ? "Warning" : "Error";
		Console.Error.WriteLine(id is null ? $"{prefix}: {message}" : $"{prefix} {id}: {message}");
	}

	/// <summary>
	/// Writes the successful check completion message to standard output.
	/// </summary>
	public void ReportCheckSuccess()
	{
		Console.WriteLine("Check completed. Code is semantically correct.");
	}
}
