using Cvolo.Core.Diagnostics;
using System.Collections.Immutable;
using System.Threading;
using Cvolo.Observability.Abstractions;

namespace Cvolo.Analysis.Queries;

/// <summary>
/// Immutable input versions for one revision. Replacing even an equal value creates a new
/// stamp; unchanged inputs retain their original stamps. No hash is used as reuse evidence.
/// </summary>
internal sealed class QueryInputs
{
	private readonly ImmutableDictionary<object, InputEntry> _entries;

	public QueryInputs()
	{
		_entries = ImmutableDictionary<object, InputEntry>.Empty;
	}

	private QueryInputs(ImmutableDictionary<object, InputEntry> entries)
	{
		_entries = entries;
	}

	public QueryInputs With<T>(QueryInput<T> key, T value)
	{
		return WithEntry(key, new InputEntry(value, new object()));
	}

	/// <summary>
	/// Captures a current value, preserving a previous version only on full value equality.
	/// The new input map includes only explicitly captured keys.
	/// </summary>
	internal QueryInputs Capture<T>(QueryInput<T> key, T value, QueryInputs? previous)
	{
		if (previous is not null && previous.TryRead(key, out var entry) && EqualityComparer<T>.Default.Equals((T)entry.Value!, value))
			return WithEntry(key, entry);

		return With(key, value);
	}

	internal QueryInputs WithEntry(object key, InputEntry entry)
	{
		return new QueryInputs(_entries.SetItem(key, entry));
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
/// <summary>
/// Source diagnostics are immutable values, not mutable compilation contexts.
/// Entries carrying diagnostics are eligible for ancestor reuse only when the
/// family opts in with immutable, revision-independent source origins.
/// </summary>
internal sealed record QueryDiagnostic(string FilePath, TextSpan Span, string Id, string Message, DiagnosticSeverity Severity);

internal enum QueryResultStatus
{
	Success,
	Dependent,
	SemanticError,
	Unsupported
}

internal sealed record QueryResult<T>(T Value, QueryResultStatus Status, IReadOnlyList<QueryDiagnostic> Diagnostics);

/// <summary>
/// Root-demand-only transfer of an already completed builder result.
/// The value and observations are immutable; the mutable builder is never retained.
/// </summary>
internal sealed record PreparedQueryValue(QueryRequest Request, object? Value, QueryResultStatus Status, IReadOnlyList<QueryDependency> Reads);

internal sealed record QueryEntry(object? Value, object Stamp, IReadOnlyList<QueryDependency> Dependencies, QueryResultStatus Status, IReadOnlyList<QueryDiagnostic> Diagnostics)
{
	internal QueryResult<T> AsResult<T>()
	{
		return new QueryResult<T>((T)Value!, Status, Diagnostics);
	}
}
internal readonly record struct QueryStatistics(long Hits, long Computations, long Reuses, int Entries)
{
	public long Evictions { get; init; }
}

internal readonly record struct QueryFamilyStatistics(long Hits, long Computations, long Reuses);

/// <summary>
/// Verification modes change retention only, never the semantic evaluator.
/// Cold retains local results without ancestor reuse. Uncached retains a dependency
/// graph for one root transaction, then discards it before the next demand.
/// </summary>
internal enum QueryCacheMode
{
	Warm,
	Cold,
	Uncached
}

/// <summary>
/// Owns one revision's publication store. Evaluation is synchronous and serialized per
/// snapshot; ancestor locks are attempted only to copy an already published candidate.
/// A busy ancestor is a reuse miss, never a prerequisite for current computation.
/// </summary>
internal sealed class QuerySnapshot(QueryInputs inputs, QuerySnapshot? parent = null, ICompilerObserver? observer = null, QueryLimits? limits = null, QueryCacheMode? mode = null)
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
	private readonly Dictionary<int, QueryReadCapture> _captures = new();
	private long _hits;
	private long _computations;
	private long _reuses;
	private long _evictions;
	private readonly Dictionary<string, QueryFamilyStatistics> _families = new(StringComparer.Ordinal);

	internal QueryInputs Inputs { get; private set; } = inputs;
	internal QueryCacheMode Mode { get; } = mode ?? parent?.Mode ?? QueryCacheMode.Warm;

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

	/// <summary>
	/// Records an immutable binding input actually read by a local consumer.
	/// Unlike a query demand this does not create a synthetic computation.
	/// Nested captures see the same stamp; uncached mode retains the observation.
	/// </summary>
	internal T ObserveBindingInput<T>(QueryInput<T> key, T value)
	{
		lock (_gate)
		{
			if (!_captures.TryGetValue(Environment.CurrentManagedThreadId, out var capture))
				return value;

			SetBindingInput(key, value);
			var entry = Inputs.Read(key);
			var dependency = new QueryDependency(key, entry.Stamp);
			for (var current = capture; current is not null; current = current.Parent)
			{
				current.Add(dependency);
			}

			return (T)entry.Value!;
		}
	}

	private InputEntry? FindAncestorInput(object key)
	{
		return Mode == QueryCacheMode.Warm && _parent is not null && _parent.TryGetTarget(out var ancestor) ? ancestor.FindInput(key) : null;
	}

	/// <summary>
	/// Ancestor input stamps are an optimization. A concurrent older
	/// computation must not delay capture of the current immutable value.
	/// </summary>
	private InputEntry? FindInput(object key)
	{
		if (!Monitor.TryEnter(_gate))
			return null;

		try
		{
			return Inputs.TryRead(key, out var entry) ? entry : null;
		}
		finally
		{
			Monitor.Exit(_gate);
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

	public QuerySnapshot ApplyChanges(QueryInputs nextInputs, QueryCacheMode? mode = null)
	{
		return new QuerySnapshot(nextInputs, this, _observer, _limits, mode);
	}

	public TResult Get<TKey, TResult>(QueryDefinition<TKey, TResult> definition, TKey key, CancellationToken cancellation = default) where TKey : notnull
	{
		return GetResult(definition, key, cancellation).Value;
	}

	/// <summary>
	/// Demands the complete result, including its status and local diagnostics.
	/// Consumers choose which diagnostics to commit; speculative child results
	/// are not automatically added to the compilation's diagnostic bag.
	/// </summary>
	public QueryResult<TResult> GetResult<TKey, TResult>(QueryDefinition<TKey, TResult> definition, TKey key, CancellationToken cancellation = default) where TKey : notnull
	{
		return GetResultCore<TResult>(definition.Request(key), null, cancellation);
	}

	/// <summary>
	/// Attempts the ordinary lifecycle for a staged producer without supplying
	/// a fresh result. On a miss the caller must run its canonical producer.
	/// </summary>
	internal bool TryGetPreparedResult<TKey, TResult>(QueryDefinition<TKey, TResult> definition, TKey key, out QueryResult<TResult> result) where TKey : notnull
	{
		try
		{
			result = GetResult(definition, key);
			return true;
		}
		catch (PreparedQueryUnavailableException)
		{
			result = null!;
			return false;
		}
	}

	/// <summary>
	/// Completes the same query lifecycle using an already produced immutable
	/// value and its observed dependencies. No nested builder runs under the
	/// evaluation gate, and no old builder can be invoked during validation.
	/// </summary>
	internal QueryResult<TResult> GetPreparedResult<TKey, TResult>(QueryDefinition<TKey, TResult> definition, TKey key,
		TResult value, QueryResultStatus status, IReadOnlyList<QueryDependency> reads, CancellationToken cancellation = default) where TKey : notnull
	{
		var request = definition.Request(key);
		var prepared = new PreparedQueryValue(request, value, status, reads);
		try
		{
			return GetResultCore<TResult>(request, prepared, cancellation);
		}
		catch (StalePreparedQueryException)
		{
			// The ordinary producer already ran. Its local output remains
			// authoritative, but a partial read set cannot authorize retention.
			return new QueryResult<TResult>(default!, QueryResultStatus.Unsupported, Array.Empty<QueryDiagnostic>());
		}
	}

	private QueryResult<TResult> GetResultCore<TResult>(QueryRequest request, PreparedQueryValue? prepared, CancellationToken cancellation)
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
				var execution = new QueryExecution(this, cancellation, _limits, prepared);
				var entry = execution.Get(request);
				// Publication may already have completed when cancellation arrives.
				// Retain that valid immutable entry, but do not return success to
				// the cancelled requester or record a completed consumer demand.
				cancellation.ThrowIfCancellationRequested();
				RecordDemand(request, entry);
				return entry.AsResult<TResult>();
			}
			finally
			{
				_executing = false;
				TrimPublishedEntries();
			}
		}
		finally
		{
			Monitor.Exit(_gate);
		}
	}

	/// <summary>
	/// Records the actual dependencies observed by a revision-local builder pass.
	/// The scope is thread-confined, nestable, and independent of cache retention.
	/// It does not authorize cross-revision reuse of the mutable builder.
	/// </summary>
	internal QueryReadCapture BeginReadCapture()
	{
		lock (_gate)
		{
			var thread = Environment.CurrentManagedThreadId;
			var capture = new QueryReadCapture(this, thread, _captures.GetValueOrDefault(thread));
			_captures[thread] = capture;
			return capture;
		}
	}

	internal void EndReadCapture(QueryReadCapture capture)
	{
		lock (_gate)
		{
			if (capture.Thread != Environment.CurrentManagedThreadId
				|| !_captures.TryGetValue(capture.Thread, out var active) || !ReferenceEquals(active, capture))
				throw new InvalidOperationException("Semantic read captures must close in their owning thread and nesting order.");

			if (capture.Parent is { } parent)
				_captures[capture.Thread] = parent;
			else
				_captures.Remove(capture.Thread);
		}
	}

	/// <summary>
	/// Captures the completed graph before eviction. Cache hits and validated
	/// ancestor entries contribute the same reads as fresh evaluations.
	/// </summary>
	private void RecordDemand(QueryRequest request, QueryEntry entry)
	{
		if (!_captures.TryGetValue(Environment.CurrentManagedThreadId, out var capture))
			return;

		for (var current = capture; current is not null; current = current.Parent)
		{
			var pending = new Stack<(QueryRequest Request, QueryEntry Entry)>();
			pending.Push((request, entry));
			while (pending.TryPop(out var item))
			{
				if (!current.Add(new QueryDependency(item.Request, item.Entry.Stamp)))
					continue;

				foreach (var dependency in item.Entry.Dependencies)
				{
					if (dependency.Key is QueryRequest child && _entries.TryGetValue(child, out var published)
						&& ReferenceEquals(published.Stamp, dependency.Stamp))
					{
						pending.Push((child, published));
					}
					else
					{
						current.Add(dependency);
					}
				}
			}
		}
	}

	public QueryStatistics Statistics
	{
		get
		{
			lock (_gate)
			{
				return new QueryStatistics(_hits, _computations, _reuses, _entries.Count) { Evictions = _evictions };
			}
		}
	}

	/// <summary>
	/// Counts work by query family independently of the observer's recording mode.
	/// </summary>
	public QueryFamilyStatistics GetFamilyStatistics(string family)
	{
		lock (_gate)
		{
			return _families.GetValueOrDefault(family);
		}
	}

	/// <summary>
	/// Applies a coarse retention limit only between root demands. A complete graph is
	/// discarded together, so no surviving result refers to an evicted dependency stamp.
	/// Input versions and previously returned immutable values remain unchanged.
	/// </summary>
	private void TrimPublishedEntries()
	{
		if (Mode != QueryCacheMode.Uncached && _entries.Count <= _limits.MaxRetainedEntries)
			return;

		_evictions += _entries.Count;
		_entries.Clear();
		_dependents.Clear();
	}

	public IReadOnlyList<QueryDependency> InspectDependencies<TKey, TResult>(QueryDefinition<TKey, TResult> definition, TKey key) where TKey : notnull
	{
		lock (_gate)
		{
			return _entries.TryGetValue(definition.Request(key), out var entry) ? entry.Dependencies : Array.Empty<QueryDependency>();
		}
	}

	/// <summary>
	/// Checks a staged producer's recorded stamp against this revision. An
	/// uncached query's entry was deliberately discarded between root demands;
	/// its actual observation can be recorded but cannot be reused by an ancestor.
	/// </summary>
	internal bool IsCurrentObservation(QueryDependency dependency)
	{
		if (dependency.Key is QueryRequest request)
		{
			if (_entries.TryGetValue(request, out var entry))
				return ReferenceEquals(entry.Stamp, dependency.Stamp);

			return Mode == QueryCacheMode.Uncached;
		}

		return Inputs.TryRead(dependency.Key, out var input) && ReferenceEquals(input.Stamp, dependency.Stamp);
	}

	internal bool TryGet(QueryRequest request, out QueryEntry entry)
	{
		if (!_entries.TryGetValue(request, out entry!))
			return false;

		_hits++;
		var statistics = _families.GetValueOrDefault(request.Name);
		_families[request.Name] = statistics with { Hits = statistics.Hits + 1 };
		Observe(request, "hit", entry.Dependencies.Count);
		return true;
	}

	internal QueryEntry? FindCandidate(QueryRequest request)
	{
		if (Mode != QueryCacheMode.Warm || !request.Reusable || _parent is null || !_parent.TryGetTarget(out var ancestor))
			return null;

		var candidate = ancestor.FindPublished(request);
		return candidate is not null && (candidate.Diagnostics.Count == 0 || request.DiagnosticsRevisionIndependent)
			? candidate
			: null;
	}

	private QueryEntry? FindPublished(QueryRequest request)
	{
		QuerySnapshot? current = this;
		while (current is not null)
		{
			// Do not wait for an older snapshot's evaluator, including during
			// cancellation or speculative validation of a descendant.
			if (!Monitor.TryEnter(current._gate))
				return null;

			try
			{
				if (current._entries.TryGetValue(request, out var entry))
					return entry;
			}
			finally
			{
				Monitor.Exit(current._gate);
			}

			current = current._parent is not null && current._parent.TryGetTarget(out var ancestor) ? ancestor : null;
		}

		return null;
	}

	internal QueryEntry Publish(QueryRequest request, object? value, object stamp, Dictionary<object, object> dependencies, QueryResultStatus status, IReadOnlyList<QueryDiagnostic> diagnostics, bool reused)
	{
		var reads = Array.AsReadOnly(dependencies.Select(read => new QueryDependency(read.Key, read.Value)).ToArray());
		var entry = new QueryEntry(value, stamp, reads, status, Array.AsReadOnly(diagnostics.Distinct().ToArray()));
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

		var statistics = _families.GetValueOrDefault(request.Name);
		if (reused)
		{
			_reuses++;
			statistics = statistics with { Reuses = statistics.Reuses + 1 };
		}
		else
		{
			_computations++;
			statistics = statistics with { Computations = statistics.Computations + 1 };
		}

		_families[request.Name] = statistics;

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
