namespace Cvolo.Analysis.Queries;

/// <summary>
/// Actual observations made during a synchronous binding or analysis operation.
/// Different stamps of the same key are retained, because a builder can publish
/// new facts during an operation. Abandoned scopes never expose partial reads.
/// </summary>
internal sealed class QueryReadCapture(QuerySnapshot snapshot, int thread, QueryReadCapture? parent) : IDisposable
{
	private readonly List<QueryDependency> _reads = [];
	private readonly HashSet<QueryDependency> _seen = [];
	private bool _closed;

	internal int Thread { get; } = thread;
	internal QueryReadCapture? Parent { get; } = parent;

	internal bool Add(QueryDependency dependency)
	{
		if (!_seen.Add(dependency))
			return false;

		_reads.Add(dependency);
		return true;
	}

	/// <summary>
	/// Completes an observation scope. The resulting ledger is revision-local,
	/// including any local query keys, and must never serve as a reusable body.
	/// </summary>
	internal IReadOnlyList<QueryDependency> Complete()
	{
		if (_closed)
			throw new InvalidOperationException("The semantic read capture is closed.");

		var result = Array.AsReadOnly(_reads.ToArray());
		Dispose();
		return result;
	}

	public void Dispose()
	{
		if (_closed)
			return;

		snapshot.EndReadCapture(this);
		_closed = true;
		_reads.Clear();
		_seen.Clear();
	}
}
