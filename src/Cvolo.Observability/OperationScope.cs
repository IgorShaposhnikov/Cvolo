using Cvolo.Observability.Abstractions;

namespace Cvolo.Observability;

/// <summary>
/// Operation scope with exactly-one-terminal semantics:
/// the first <see cref="Complete"/> or <see cref="Dispose"/> wins, later terminals are
/// ignored. Elapsed time comes from the observer's monotonic clock, never UTC math.
/// </summary>
internal sealed class OperationScope(CompilerObserver observer, string operationId, OperationStart start) : IOperationScope
{
	/// <summary>
	/// Monotonic timestamp captured when the scope was created.
	/// </summary>
	private readonly long _startTimestamp = observer.ClockTimestamp();

	/// <summary>
	/// Atomic flag marking whether the single terminal event was claimed.
	/// </summary>
	private int _completed;

	/// <summary>
	/// Identifier shared by the operation start and terminal events.
	/// </summary>
	public string OperationId
	{
		get => operationId;
	}

	/// <summary>
	/// True after the single terminal event has been claimed by Complete or Dispose.
	/// </summary>
	public bool IsCompleted
	{
		get => Volatile.Read(ref _completed) != 0;
	}

	/// <summary>
	/// Claims the single terminal slot and emits a completed, cancelled, or faulted event.
	/// </summary>
	/// <param name="outcome">
	/// Terminal outcome; cancelled and faulted select their suffix, and any other value
	/// derives completed.
	/// </param>
	/// <param name="reason">
	/// Optional machine reason code forwarded to the terminal event.
	/// </param>
	/// <param name="elapsedUs">
	/// Optional caller-measured duration; when omitted, monotonic elapsed time is measured
	/// from scope creation.
	/// </param>
	/// <param name="attributes">
	/// Optional terminal attribute pairs forwarded unchanged.
	/// </param>
	/// <remarks>
	/// Later Complete or Dispose calls are ignored once the terminal slot is claimed.
	/// </remarks>
	public void Complete(string outcome, string? reason = null, long? elapsedUs = null, IReadOnlyList<KeyValuePair<string, string>>? attributes = null)
	{
		if (!TryClaimTerminal())
			return;

		EmitTerminal(outcome, reason, elapsedUs, attributes);
	}

	/// <summary>
	/// Emits the implicit incomplete terminal when disposal wins the terminal slot before
	/// an explicit completion.
	/// </summary>
	/// <remarks>
	/// Disposal after a completed or failed operation is a no-op, and disposal never throws.
	/// </remarks>
	public void Dispose()
	{
		if (!TryClaimTerminal())
			return;

		// Implicit terminal: honest label, never claiming an observed success.
		EmitTerminal("incomplete", "scope_disposed_without_completion", elapsedUs: null, attributes: null);
	}

	/// <summary>
	/// Atomically claims the scope's only terminal emission.
	/// </summary>
	/// <returns>
	/// <see langword="true"/> for the first caller; <see langword="false"/> for later callers.
	/// </returns>
	private bool TryClaimTerminal()
	{
		return Interlocked.Exchange(ref _completed, 1) == 0;
	}

	/// <summary>
	/// Builds and emits the terminal event from the recorded start metadata for the single
	/// terminal winner.
	/// </summary>
	/// <remarks>
	/// The caller must have claimed the terminal slot through <see cref="TryClaimTerminal"/>.
	/// </remarks>
	private void EmitTerminal(string outcome, string? reason, long? elapsedUs, IReadOnlyList<KeyValuePair<string, string>>? attributes)
	{
		var eventName = DeriveTerminalEvent(start.Event, outcome);

		var terminal = new CompilerEvent
		{
			Event = eventName,
			Kind = start.Kind,
			Detail = start.Detail,
			Priority = start.Priority,
			Stage = start.Stage,
			Outcome = outcome,
			Reason = reason,
			ElapsedUs = elapsedUs ?? observer.ElapsedUs(_startTimestamp),
			OperationId = operationId,
			ParentOperationId = start.ParentOperationId,
			RequestUid = start.RequestUid,
			RpcRequestId = start.RpcRequestId,
			AnalysisId = start.AnalysisId,
			SnapshotId = start.SnapshotId,
			DocumentSessionId = start.DocumentSessionId,
			DocumentVersion = start.DocumentVersion,
			Attributes = attributes,
		};

		observer.EmitTerminal(eventName, terminal);
	}

	/// <summary>
	/// Stage-specific spans close with their own event family: <c>bind.pass.started</c>
	/// closes as <c>bind.pass.completed/cancelled/faulted</c>; the generic
	/// <c>operation.started</c> closes as <c>operation.completed</c> etc.
	/// </summary>
	private static string DeriveTerminalEvent(string startEvent, string outcome)
	{
		var suffix = outcome switch
		{
			"cancelled" => "cancelled",
			"faulted" => "faulted",
			_ => "completed",
		};

		const string startedSuffix = ".started";

		if (startEvent.EndsWith(startedSuffix, StringComparison.Ordinal))
		{
			return startEvent[..^startedSuffix.Length] + "." + suffix;
		}

		return "operation." + suffix;
	}
}
