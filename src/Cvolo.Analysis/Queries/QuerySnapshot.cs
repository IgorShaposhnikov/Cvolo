using System.Threading;

namespace Cvolo.Analysis.Queries;

/// <summary>
/// Immutable input versions for one revision. Replacing even an equal value creates a new
/// stamp; unchanged inputs retain their original stamps. No hash is used as reuse evidence.
/// </summary>
internal sealed class QueryInputs
{
	private readonly Dictionary<object, InputEntry> _entries;

	public QueryInputs()
	{
		_entries = new();
	}

	private QueryInputs(Dictionary<object, InputEntry> entries)
	{
		_entries = entries;
	}

	public QueryInputs With<T>(QueryInput<T> key, T value)
	{
		var entries = new Dictionary<object, InputEntry>(_entries);
		entries[key] = new InputEntry(value, new object());
		return new QueryInputs(entries);
	}

	internal InputEntry Read(object key)
	{
		return _entries[key];
	}
}

internal sealed record InputEntry(object? Value, object Stamp);
internal sealed record QueryDependency(object Key, object Stamp);
internal sealed record QueryEntry(object? Value, object Stamp, IReadOnlyList<QueryDependency> Dependencies);
internal readonly record struct QueryStatistics(long Hits, long Computations, long Reuses, int Entries);

/// <summary>
/// Owns one revision's publication store. Evaluation is synchronous and serialized per
/// snapshot; ancestor locks are only acquired to copy an already published candidate.
/// </summary>
internal sealed class QuerySnapshot(QueryInputs inputs, QuerySnapshot? parent = null)
{
	private readonly object _gate = new();
	private readonly Dictionary<QueryRequest, QueryEntry> _entries = new();
	private long _hits;
	private long _computations;
	private long _reuses;

	internal QueryInputs Inputs { get; } = inputs;

	public QuerySnapshot ApplyChanges(QueryInputs nextInputs)
	{
		return new QuerySnapshot(nextInputs, this);
	}

	public TResult Get<TKey, TResult>(QueryDefinition<TKey, TResult> definition, TKey key, CancellationToken cancellation = default) where TKey : notnull
	{
		lock (_gate)
		{
			cancellation.ThrowIfCancellationRequested();
			var execution = new QueryExecution(this, cancellation);
			return (TResult)execution.Get(definition.Request(key)).Value!;
		}
	}

	public QueryStatistics Statistics
	{
		get
		{
			lock (_gate)
			{
				return new QueryStatistics(_hits, _computations, _reuses, _entries.Count);
			}
		}
	}

	public IReadOnlyList<QueryDependency> InspectDependencies<TKey, TResult>(QueryDefinition<TKey, TResult> definition, TKey key) where TKey : notnull
	{
		lock (_gate)
		{
			return _entries.TryGetValue(definition.Request(key), out var entry) ? entry.Dependencies : Array.Empty<QueryDependency>();
		}
	}

	internal bool TryGet(QueryRequest request, out QueryEntry entry)
	{
		if (!_entries.TryGetValue(request, out entry!))
			return false;

		_hits++;
		return true;
	}

	internal QueryEntry? FindCandidate(QueryRequest request)
	{
		if (!request.Reusable || parent is null)
			return null;

		return parent.FindPublished(request);
	}

	private QueryEntry? FindPublished(QueryRequest request)
	{
		lock (_gate)
		{
			if (_entries.TryGetValue(request, out var entry))
				return entry;
		}

		return parent?.FindPublished(request);
	}

	internal QueryEntry Publish(QueryRequest request, object? value, object stamp, Dictionary<object, object> dependencies, bool reused)
	{
		var reads = Array.AsReadOnly(dependencies.Select(read => new QueryDependency(read.Key, read.Value)).ToArray());
		var entry = new QueryEntry(value, stamp, reads);
		_entries.Add(request, entry);

		if (reused)
			_reuses++;
		else
			_computations++;

		return entry;
	}
}
