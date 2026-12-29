namespace Cvolo.Observability.Abstractions;

/// <summary>
/// Instrumentation depth (§31), independent of source-consent axis:
/// L0 = boundary (all public entry points / pipeline transitions),
/// L1 = phase (parser, binder passes, resolution, indexes, feature execution),
/// L2 = targeted forensic (bounded, TTL-limited inner validators).
/// </summary>
public enum DiagnosticDetail
{
	/// <summary>
	/// Boundary depth covering all public entry points and pipeline transitions.
	/// </summary>
	L0 = 0,

	/// <summary>
	/// Phase depth covering parser, binder passes, resolution, indexes, and feature execution.
	/// </summary>
	L1 = 1,

	/// <summary>
	/// Targeted forensic depth covering bounded, TTL-limited inner validators.
	/// </summary>
	L2 = 2,
}
