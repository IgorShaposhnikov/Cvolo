namespace Cvolo.Core.Diagnostics;

public class DiagnosticBag
{
	private readonly List<Diagnostic> _diagnostics = [];

	public IReadOnlyList<Diagnostic> Diagnostics => _diagnostics;
	public bool HasErrors => _diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);
	public bool HasWarnings => _diagnostics.Any(d => d.Severity == DiagnosticSeverity.Warning);

	public void Report(CompilationContext context, TextSpan span, string message, string diagnosticId)
	{
		_diagnostics.Add(new Diagnostic(context, span, message, DiagnosticSeverity.Error, diagnosticId));
	}

	public void ReportWarning(CompilationContext context, TextSpan span, string message, string id)
	{
		_diagnostics.Add(new Diagnostic(context, span, message, DiagnosticSeverity.Warning, id));
	}

	public void AddRange(DiagnosticBag other)
	{
		_diagnostics.AddRange(other._diagnostics);
	}

	/// <summary>
	/// Detaches findings produced by a provisional semantic candidate. The caller
	/// publishes only the findings belonging to the selected or final failed candidate.
	/// </summary>
	public IReadOnlyList<Diagnostic> TakeSince(int start)
	{
		var diagnostics = _diagnostics.GetRange(start, _diagnostics.Count - start).AsReadOnly();
		_diagnostics.RemoveRange(start, _diagnostics.Count - start);
		return diagnostics;
	}

	/// <summary>
	/// Publishes previously captured findings without changing their source locations.
	/// </summary>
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
	public void Suppress(string diagnosticId, TextSpan span)
	{
		_diagnostics.RemoveAll(d => d.Id == diagnosticId
			&& d.Span.Start == span.Start
			&& d.Span.End == span.End);
	}
}
