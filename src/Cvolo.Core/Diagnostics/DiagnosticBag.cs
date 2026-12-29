namespace Cvolo.Core.Diagnostics;

/// <summary>
/// Collects diagnostics produced during one compilation phase.
/// </summary>
public class DiagnosticBag
{
	/// <summary>
	/// Backing list of collected diagnostics in report order.
	/// </summary>
	private readonly List<Diagnostic> _diagnostics = [];

	/// <summary>
	/// Read-only view of diagnostics collected by this bag.
	/// </summary>
	public IReadOnlyList<Diagnostic> Diagnostics => _diagnostics;

	/// <summary>
	/// Indicates whether this bag contains any error diagnostic.
	/// </summary>
	public bool HasErrors => _diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);

	/// <summary>
	/// Indicates whether this bag contains any warning diagnostic.
	/// </summary>
	public bool HasWarnings => _diagnostics.Any(d => d.Severity == DiagnosticSeverity.Warning);

	/// <summary>
	/// Appends one error diagnostic.
	/// </summary>
	/// <param name="context">Compilation context containing the diagnostic source.</param>
	/// <param name="span">Source span associated with the diagnostic.</param>
	/// <param name="message">Human-readable diagnostic message.</param>
	/// <param name="diagnosticId">Stable diagnostic identifier.</param>
	public void Report(CompilationContext context, TextSpan span, string message, string diagnosticId)
	{
		_diagnostics.Add(new Diagnostic(context, span, message, DiagnosticSeverity.Error, diagnosticId));
	}

	/// <summary>
	/// Appends one warning diagnostic.
	/// </summary>
	/// <param name="context">Compilation context containing the diagnostic source.</param>
	/// <param name="span">Source span associated with the diagnostic.</param>
	/// <param name="message">Human-readable diagnostic message.</param>
	/// <param name="id">Stable diagnostic identifier.</param>
	public void ReportWarning(CompilationContext context, TextSpan span, string message, string id)
	{
		_diagnostics.Add(new Diagnostic(context, span, message, DiagnosticSeverity.Warning, id));
	}

	/// <summary>
	/// Appends all diagnostics from another bag.
	/// </summary>
	/// <param name="other">Bag whose diagnostics are copied in order.</param>
	public void AddRange(DiagnosticBag other)
	{
		_diagnostics.AddRange(other._diagnostics);
	}

	/// <summary>
	/// Detaches findings produced by a provisional semantic candidate. The caller
	/// publishes only the findings belonging to the selected or final failed candidate.
	/// </summary>
	/// <param name="start">Index in the bag from which findings are removed.</param>
	/// <returns>
	/// The detached diagnostics in original order.
	/// </returns>
	public IReadOnlyList<Diagnostic> TakeSince(int start)
	{
		var diagnostics = _diagnostics.GetRange(start, _diagnostics.Count - start).AsReadOnly();
		_diagnostics.RemoveRange(start, _diagnostics.Count - start);

		return diagnostics;
	}

	/// <summary>
	/// Publishes previously captured findings without changing their source locations.
	/// </summary>
	/// <param name="diagnostics">Diagnostics to append in enumeration order.</param>
	public void AddDiagnostics(IEnumerable<Diagnostic> diagnostics)
	{
		_diagnostics.AddRange(diagnostics);
	}

	/// <summary>
	/// Removes an already-reported diagnostic with the given stable id at the exact span.
	/// Used for diagnostic precedence: when a read is primarily an ownership / use-after-move
	/// failure, the associated possibly-uninitialized read diagnostic at the same span is
	/// suppressed so the ownership diagnostic is the single reported cause.
	/// </summary>
	/// <param name="diagnosticId">Stable identifier of the diagnostic to remove.</param>
	/// <param name="span">Exact source span to match.</param>
	public void Suppress(string diagnosticId, TextSpan span)
	{
		_diagnostics.RemoveAll(d => d.Id == diagnosticId
			&& d.Span.Start == span.Start
			&& d.Span.End == span.End);
	}
}
