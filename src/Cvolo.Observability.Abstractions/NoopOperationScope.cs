namespace Cvolo.Observability.Abstractions;

/// <summary>
/// Shared no-op scope: a single reusable instance so disabled paths allocate nothing (§30, §39).
/// </summary>
public sealed class NoopOperationScope : IOperationScope
{
	/// <summary>
	/// Shared stateless operation scope returned when observation is disabled.
	/// </summary>
	public static NoopOperationScope Instance { get; } = new();

	/// <summary>
	/// Prevents external construction so only the shared instance is used.
	/// </summary>
	private NoopOperationScope()
	{
	}

	/// <summary>
	/// Returns an empty operation identifier for the no-op scope.
	/// </summary>
	public string OperationId => string.Empty;

	/// <summary>
	/// Reports that the no-op scope is never marked completed.
	/// </summary>
	public bool IsCompleted => false;

	/// <summary>
	/// Ignores one terminal outcome for the no-op scope.
	/// </summary>
	public void Complete(string outcome, string? reason = null, long? elapsedUs = null, IReadOnlyList<KeyValuePair<string, string>>? attributes = null)
	{
	}

	/// <summary>
	/// Releases the no-op scope without recording an outcome.
	/// </summary>
	public void Dispose()
	{
	}
}
