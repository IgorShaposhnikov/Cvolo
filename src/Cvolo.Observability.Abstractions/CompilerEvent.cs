namespace Cvolo.Observability.Abstractions;

/// <summary>
/// Small immutable event passed by <c>in</c> to <see cref="ICompilerObserver.Emit"/> (§30, §59).
/// Only the observer runtime stamps wall/monotonic time and producer sequence;
/// absent fields are never filled with fabricated values (§4).
/// </summary>
public readonly struct CompilerEvent
{
	/// <summary>
	/// Canonical stable machine event name, e.g. <c>operation.completed</c> (§38).
	/// </summary>
	public required string Event { get; init; }

	/// <summary>
	/// Coarse classification used for cheap observer gating.
	/// </summary>
	public CompilerEventKind Kind { get; init; }

	/// <summary>
	/// Instrumentation depth at which the event was recorded.
	/// </summary>
	public DiagnosticDetail Detail { get; init; }

	/// <summary>
	/// Queue priority class assigned to the event.
	/// </summary>
	public EventPriority Priority { get; init; }

	/// <summary>
	/// Canonical stage name from the tooling stage list (§8), when applicable.
	/// </summary>
	public string? Stage { get; init; }

	/// <summary>
	/// Structured machine outcome (found/not_found/cancelled/faulted/...) — never prose.
	/// </summary>
	public string? Outcome { get; init; }

	/// <summary>
	/// Structured machine reason code, when the outcome needs an explaining fact (§9).
	/// </summary>
	public string? Reason { get; init; }

	/// <summary>
	/// Monotonic-clock duration in microseconds; never derived from UTC subtraction (§4, §8).
	/// </summary>
	public long? ElapsedUs { get; init; }

	/// <summary>
	/// Identifier of the operation span associated with the event.
	/// </summary>
	public string? OperationId { get; init; }

	/// <summary>
	/// Identifier of the parent operation span, when the event is nested.
	/// </summary>
	public string? ParentOperationId { get; init; }

	/// <summary>
	/// Globally unique internal request key including server instance (§5).
	/// </summary>
	public string? RequestUid { get; init; }

	/// <summary>
	/// Typed protocol request id, when observable at the boundary (§21.1).
	/// </summary>
	public RpcRequestId? RpcRequestId { get; init; }

	/// <summary>
	/// Identifier of the analysis run associated with the event.
	/// </summary>
	public string? AnalysisId { get; init; }

	/// <summary>
	/// Identifier of the semantic snapshot associated with the event.
	/// </summary>
	public string? SnapshotId { get; init; }

	/// <summary>
	/// Identifier of the symbol index associated with the event.
	/// </summary>
	public string? IndexId { get; init; }

	/// <summary>
	/// Identifier of the workspace generation associated with the event.
	/// </summary>
	public string? GenerationId { get; init; }

	/// <summary>
	/// Identifier of the document session associated with the event.
	/// </summary>
	public string? DocumentSessionId { get; init; }

	/// <summary>
	/// Document version associated with the event, when the event refers to an open document.
	/// </summary>
	public long? DocumentVersion { get; init; }

	/// <summary>
	/// Identifier of the client action that triggered the event, when known.
	/// </summary>
	public string? ClientActionId { get; init; }

	/// <summary>
	/// Extra structured string attributes (stable machine values only; never source text in
	/// basic/detailed — privacy classification happens before emit, §60).
	/// The list must already be materialized: observers never enumerate lazily-computed
	/// projections after <c>IsEnabled</c> (§39).
	/// </summary>
	public IReadOnlyList<KeyValuePair<string, string>>? Attributes { get; init; }
}
