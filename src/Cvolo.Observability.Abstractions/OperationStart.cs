namespace Cvolo.Observability.Abstractions;

/// <summary>
/// Parameters for opening an operation scope (§30). A scope is closed by exactly one
/// terminal outcome; elapsed time is measured with a monotonic clock by the observer.
/// </summary>
public readonly struct OperationStart
{
	/// <summary>
	/// Canonical event name for the started span, e.g. <c>operation.started</c> or a stage-specific
	/// start (§38).
	/// </summary>
	public required string Event { get; init; }

	/// <summary>
	/// Machine operation/stage name, e.g. <c>bind.project</c> (§8 stage list).
	/// </summary>
	public string? Stage { get; init; }

	/// <summary>
	/// Coarse classification of the started event.
	/// </summary>
	public CompilerEventKind Kind { get; init; }

	/// <summary>
	/// Depth this span is recorded at; gated by the observer's current mode (§31).
	/// </summary>
	public DiagnosticDetail Detail { get; init; }

	/// <summary>
	/// Queue priority class assigned to the started event.
	/// </summary>
	public EventPriority Priority { get; init; }

	/// <summary>
	/// Pre-assigned operation id; when null the observer assigns a fresh one.
	/// </summary>
	public string? OperationId { get; init; }

	/// <summary>
	/// Identifier of the parent operation span, when the new span is nested.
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
	/// Identifier of the analysis run associated with the started span.
	/// </summary>
	public string? AnalysisId { get; init; }

	/// <summary>
	/// Identifier of the semantic snapshot associated with the started span.
	/// </summary>
	public string? SnapshotId { get; init; }

	/// <summary>
	/// Identifier of the document session associated with the started span.
	/// </summary>
	public string? DocumentSessionId { get; init; }

	/// <summary>
	/// Document version associated with the started span, when it refers to an open document.
	/// </summary>
	public long? DocumentVersion { get; init; }

	/// <summary>
	/// Extra structured string attributes attached to the started event.
	/// </summary>
	public IReadOnlyList<KeyValuePair<string, string>>? Attributes { get; init; }
}
