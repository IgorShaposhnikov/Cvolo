using System.Threading;
using Cvolo.Observability.Abstractions;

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
		return WithEntry(key, new InputEntry(value, new object()));
	}

	internal QueryInputs WithEntry(object key, InputEntry entry)
	{
		var entries = new Dictionary<object, InputEntry>(_entries);
		entries[key] = entry;
		return new QueryInputs(entries);
	}

	internal InputEntry Read(object key)
	{
		return _entries[key];
	}

	internal bool TryRead(object key, out InputEntry entry)
	{
		return _entries.TryGetValue(key, out entry!);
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
internal sealed class QuerySnapshot(QueryInputs inputs, QuerySnapshot? parent = null, ICompilerObserver? observer = null, QueryLimits? limits = null)
{
	private readonly object _gate = new();
	private readonly QueryLimits _limits = limits ?? new QueryLimits();
	private bool _executing;
	// A weak ancestor link permits reuse while the previous revision is live without
	// pinning an unbounded chain of obsolete compilation snapshots.
	private readonly WeakReference<QuerySnapshot>? _parent = parent is null ? null : new(parent);
	private readonly ICompilerObserver _observer = observer ?? NoopCompilerObserver.Instance;
	private readonly Dictionary<QueryRequest, QueryEntry> _entries = new();
	private readonly Dictionary<object, HashSet<QueryRequest>> _dependents = new();
	private long _hits;
	private long _computations;
	private long _reuses;

	internal QueryInputs Inputs { get; private set; } = inputs;

	/// <summary>
	/// Updates a binding-stage input before demand. Previously published entries are
	/// invalidated transitively within this builder; ancestor revisions remain untouched.
	/// Only immutable values may be supplied. Equal values retain the original stamp.
	/// </summary>
	internal void SetBindingInput<T>(QueryInput<T> key, T value)
	{
		lock (_gate)
		{
			if (_executing)
				throw new InvalidOperationException("Cannot replace semantic inputs during query evaluation.");

			if (Inputs.TryRead(key, out var existing) && EqualityComparer<T>.Default.Equals((T)existing.Value!, value))
				return;

			// An ancestor's stamp is reusable only after comparing the complete immutable
			// input value. An absent input is never inherited without a current capture.
			var ancestor = FindAncestorInput(key);
			var entry = ancestor is not null && EqualityComparer<T>.Default.Equals((T)ancestor.Value!, value)
				? ancestor
				: new InputEntry(value, new object());
			Inputs = Inputs.WithEntry(key, entry);
			InvalidateDependents(key);
		}
	}

	private InputEntry? FindAncestorInput(object key)
	{
		return _parent is not null && _parent.TryGetTarget(out var ancestor) ? ancestor.FindInput(key) : null;
	}

	private InputEntry? FindInput(object key)
	{
		lock (_gate)
		{
			return Inputs.TryRead(key, out var entry) ? entry : null;
		}
	}

	/// <summary>
	/// Walks reverse edges from a changed input, removing each affected publication once.
	/// Unrelated query families and ancestor publications remain intact.
	/// </summary>
	private void InvalidateDependents(object key)
	{
		var pending = new Queue<object>();
		pending.Enqueue(key);
		while (pending.TryDequeue(out var changed))
		{
			if (!_dependents.Remove(changed, out var affected))
				continue;

			foreach (var request in affected.ToArray())
			{
				if (!_entries.Remove(request, out var entry))
					continue;

				foreach (var dependency in entry.Dependencies)
				{
					if (!_dependents.TryGetValue(dependency.Key, out var readers))
						continue;

					readers.Remove(request);
					if (readers.Count == 0)
						_dependents.Remove(dependency.Key);
				}

				pending.Enqueue(request);
			}
		}
	}

	public QuerySnapshot ApplyChanges(QueryInputs nextInputs)
	{
		return new QuerySnapshot(nextInputs, this, _observer, _limits);
	}

	public TResult Get<TKey, TResult>(QueryDefinition<TKey, TResult> definition, TKey key, CancellationToken cancellation = default) where TKey : notnull
	{
		// A waiting requester may cancel independently of the active evaluation.
		while (!Monitor.TryEnter(_gate, 25))
			cancellation.ThrowIfCancellationRequested();

		try
		{
			cancellation.ThrowIfCancellationRequested();
			if (_executing)
				throw new InvalidOperationException("Nested semantic demands must use QueryContext.Require.");

			_executing = true;
			try
			{
				var execution = new QueryExecution(this, cancellation, _limits);
				return (TResult)execution.Get(definition.Request(key)).Value!;
			}
			finally
			{
				_executing = false;
			}
		}
		finally
		{
			Monitor.Exit(_gate);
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
		Observe(request, "hit", entry.Dependencies.Count);
		return true;
	}

	internal QueryEntry? FindCandidate(QueryRequest request)
	{
		if (!request.Reusable || _parent is null || !_parent.TryGetTarget(out var ancestor))
			return null;

		return ancestor.FindPublished(request);
	}

	private QueryEntry? FindPublished(QueryRequest request)
	{
		lock (_gate)
		{
			if (_entries.TryGetValue(request, out var entry))
				return entry;
		}

		return _parent is not null && _parent.TryGetTarget(out var ancestor) ? ancestor.FindPublished(request) : null;
	}

	internal QueryEntry Publish(QueryRequest request, object? value, object stamp, Dictionary<object, object> dependencies, bool reused)
	{
		var reads = Array.AsReadOnly(dependencies.Select(read => new QueryDependency(read.Key, read.Value)).ToArray());
		var entry = new QueryEntry(value, stamp, reads);
		_entries.Add(request, entry);
		foreach (var read in reads)
		{
			if (!_dependents.TryGetValue(read.Key, out var readers))
			{
				readers = new HashSet<QueryRequest>();
				_dependents.Add(read.Key, readers);
			}

			readers.Add(request);
		}

		if (reused)
			_reuses++;
		else
			_computations++;

		Observe(request, reused ? "reuse" : "computed", reads.Count);
		return entry;
	}

	/// <summary>
	/// Emits only family and work counts, never source text or query keys.
	/// A defective observer cannot affect query publication or semantic output.
	/// </summary>
	private void Observe(QueryRequest request, string outcome, int dependencies)
	{
		try
		{
			if (!_observer.IsEnabled(CompilerEventKind.Phase, DiagnosticDetail.L1))
				return;

			_observer.Emit(new CompilerEvent
			{
				Event = "semantic.query.completed",
				Stage = "semantic.query",
				Kind = CompilerEventKind.Phase,
				Detail = DiagnosticDetail.L1,
				Outcome = outcome,
				Attributes =
				[
					new("family", request.Name),
					new("dependencyCount", dependencies.ToString(System.Globalization.CultureInfo.InvariantCulture)),
				],
			});
		}
		catch (Exception)
		{
			// Observation is not part of semantic evaluation.
		}
	}
}
