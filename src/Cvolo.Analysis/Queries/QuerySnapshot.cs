using System.Collections.Immutable;
using Cvolo.Core.Diagnostics;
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
		if (previous is not null && previous.TryRead(key, out var entry) && ValuesEqual(entry.Value, value))
			return WithEntry(key, entry);

		return With(key, value);
	}

	/// <summary>
	/// Captures an untyped additional input while preserving its stamp only when the complete
	/// immutable value is equal to the previous revision's capture.
	/// </summary>
	internal QueryInputs CaptureValue(object key, object? value, QueryInputs? previous)
	{
		if (previous is not null && previous.TryRead(key, out var entry) && ValuesEqual(entry.Value, value))
			return WithEntry(key, entry);

		return WithEntry(key, new InputEntry(value, new object()));
	}

	/// <summary>
	/// Compares captured input values by their complete semantic content. Immutable arrays do not
	/// implement structural equality, so session policies and key manifests compare elementwise.
	/// </summary>
	internal static bool ValuesEqual(object? left, object? right)
	{
		if (ReferenceEquals(left, right))
			return true;

		if (left is null || right is null)
			return false;

		if (left is CompilationSessionPolicy leftPolicy && right is CompilationSessionPolicy rightPolicy)
		{
			var samePaths = leftPolicy.BaseSourcePaths.SequenceEqual(rightPolicy.BaseSourcePaths, StringComparer.Ordinal);
			var sameSystemPaths = leftPolicy.SystemSourcePaths.SequenceEqual(rightPolicy.SystemSourcePaths, StringComparer.Ordinal);
			return leftPolicy.StrictOption == rightPolicy.StrictOption
				&& leftPolicy.LegacyVisibility == rightPolicy.LegacyVisibility
				&& samePaths
				&& sameSystemPaths;
		}

		if (left is ImmutableArray<string> leftKeys && right is ImmutableArray<string> rightKeys)
			return leftKeys.SequenceEqual(rightKeys, StringComparer.Ordinal);

		if (left is IStructuralInputValue && right is IStructuralInputValue && left.GetType() == right.GetType())
			return QueryValueComparer.ValuesEqual(left, right);

		return Equals(left, right);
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
/// family opts in with revision-independent origins and its contract proves or
/// remaps every diagnostic origin for the current snapshot.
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

internal sealed record QueryEntry(object? Value, object Stamp, IReadOnlyList<QueryDependency> Dependencies, QueryResultStatus Status, IReadOnlyList<QueryDiagnostic> Diagnostics, QueryResultEvidence? Evidence = null)
{
	internal QueryResult<T> AsResult<T>()
	{
		return new QueryResult<T>((T)Value!, Status, Diagnostics);
	}
}
internal readonly record struct QueryStatistics(long Hits, long Computations, long Reuses, int Entries)
{
	public long Evictions { get; init; }
	public long Invalidations { get; init; }
	public long ValidationMisses { get; init; }
	public long Cycles { get; init; }
	public long Cancellations { get; init; }
	public long ReleasedEntries { get; init; }
	public long RetainedBytes { get; init; }
	public long InFlight { get; init; }
}

internal readonly record struct QueryFamilyStatistics(long Hits, long Computations, long Reuses)
{
	/// <summary>Invalidations recorded for demands of this family in the owning snapshot.</summary>
	public long Invalidations { get; init; }
	/// <summary>Dependency cycles detected while demanding this family.</summary>
	public long Cycles { get; init; }
	/// <summary>Cancelled root demands of this family.</summary>
	public long Cancellations { get; init; }
	/// <summary>Reuse candidates rejected for this family.</summary>
	public long ValidationMisses { get; init; }
	/// <summary>Fresh computations are the family's miss and recompute counts until a hit or reuse occurs.</summary>
	public long Misses => Computations;
	public long Recomputed => Computations;
}

/// <summary>
/// Opt-in runtime observations that are not part of semantic equality evidence.
/// Duration is reported only through this separate projection so deterministic
/// statistics stay comparable across equivalent executions.
/// </summary>
internal readonly record struct QueryObservabilityStatistics(
	long Hits,
	long Computations,
	long Reuses,
	long Invalidations,
	long ValidationMisses,
	long Cycles,
	long Cancellations,
	long Evictions,
	long ReleasedEntries,
	long RetainedBytes,
	long InFlight,
	long TotalEvaluationTicks);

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
internal sealed class QuerySnapshot(QueryInputs inputs, QuerySnapshot? parent = null, ICompilerObserver? observer = null, QueryLimits? limits = null, QueryCacheMode? mode = null) : IDisposable
{
	private readonly object _gate = new();
	private readonly QueryLimits _limits = limits ?? new QueryLimits();
	private bool _executing;
	private bool _disposed;
	private long _invalidations;
	private long _validationMisses;
	private long _cycles;
	private long _cancellations;
	private long _releasedEntries;
	private long _inFlight;
	private long _totalEvaluationTicks;
	private long _observedOperations;
	// A weak ancestor link permits reuse while the previous revision is live without
	// pinning an unbounded chain of obsolete compilation snapshots.
	private readonly WeakReference<QuerySnapshot>? _parent = parent is null ? null : new(parent);
	private readonly ICompilerObserver _observer = observer ?? NoopCompilerObserver.Instance;
	private readonly Dictionary<QueryRequest, QueryEntry> _entries = new();
	private readonly Dictionary<object, HashSet<QueryRequest>> _dependents = new();
	private readonly Dictionary<int, QueryReadCapture> _captures = new();
	private readonly LinkedList<QueryRequest> _retentionOrder = new();
	private readonly Dictionary<QueryRequest, LinkedListNode<QueryRequest>> _retentionNodes = new();
	private long _hits;
	private long _computations;
	private long _reuses;
	private long _evictions;
	private long _pinCount;
	private long _operationStarted;
	private readonly Dictionary<string, QueryFamilyStatistics> _families = new(StringComparer.Ordinal);

	internal QueryInputs Inputs { get; private set; } = inputs;
	internal QueryCacheMode Mode { get; } = mode ?? parent?.Mode ?? QueryCacheMode.Warm;

	/// <summary>
	/// Identity token for this exact analyzed revision. Input stamps track
	/// query reuse while origin chains use this snapshot identity to reject
	/// origins from another edit or remapped revision.
	/// </summary>
	internal object RevisionIdentity { get; } = new();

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

			if (Inputs.TryRead(key, out var existing) && QueryInputs.ValuesEqual(existing.Value, value))
				return;

			// An ancestor's stamp is reusable only after comparing the complete immutable
			// input value. An absent input is never inherited without a current capture.
			var ancestor = FindAncestorInput(key);
			var entry = ancestor is not null && QueryInputs.ValuesEqual(ancestor.Value, value)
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
		var invalidated = new List<QueryRequest>();
		pending.Enqueue(key);
		while (pending.TryDequeue(out var changed))
		{
			if (!_dependents.Remove(changed, out var affected))
				continue;

			foreach (var request in affected.ToArray())
			{
				if (!_entries.Remove(request, out var entry))
					continue;

				_invalidations++;
				RemoveRetention(request);
				var family = _families.GetValueOrDefault(request.Name);
				_families[request.Name] = family with { Invalidations = family.Invalidations + 1 };
				invalidated.Add(request);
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

		if (invalidated.Count == 0)
			return;

		foreach (var group in invalidated.GroupBy(request => request.Name, StringComparer.Ordinal))
			ObserveRuntime("semantic.query.invalidated", "invalidated", group.Key, group.Count());
	}

	public QuerySnapshot ApplyChanges(QueryInputs nextInputs, QueryCacheMode? mode = null)
	{
		return new QuerySnapshot(nextInputs, this, _observer, _limits, mode);
	}

	/// <summary>
	/// Releases retained graph state owned by this revision. Immutable inputs and values already
	/// returned to consumers remain valid; a later demand transparently recomputes if needed.
	/// Disposing while a pin lease is live marks the snapshot disposed and defers graph release
	/// until the last lease is returned, so live pinned consumers keep their retained results.
	/// </summary>
	public void Dispose()
	{
		lock (_gate)
		{
			if (_disposed)
				return;

			_disposed = true;
			if (_pinCount == 0)
				ReleaseRetainedEntries(countAsEviction: false);
		}
	}

	/// <summary>
	/// Pins this snapshot's retained publication graph against bounded eviction and deferred
	/// disposal. The returned lease is idempotent; disposing it when the owner has already been
	/// disposed completes the deferred release. New pins are rejected after owner disposal.
	/// </summary>
	internal IDisposable Pin()
	{
		lock (_gate)
		{
			if (_disposed)
				throw new ObjectDisposedException(nameof(QuerySnapshot));

			_pinCount++;
			return new PinLease(this);
		}
	}

	internal bool IsPinned
	{
		get
		{
			lock (_gate)
			{
				return _pinCount > 0;
			}
		}
	}

	private void ReleasePin()
	{
		lock (_gate)
		{
			if (_pinCount <= 0)
				return;

			_pinCount--;
			if (_pinCount != 0)
				return;

			if (_disposed)
			{
				ReleaseRetainedEntries(countAsEviction: false);
			}
			else
			{
				TrimPublishedEntries();
			}
		}
	}

	/// <summary>
	/// Explicitly drops the current publication graph without changing input stamps. The
	/// snapshot remains usable and may repopulate; no consumer can observe a partial graph.
	/// </summary>
	internal void ReleaseRetainedEntries(bool countAsEviction = false)
	{
		var count = _entries.Count;
		if (count == 0)
			return;

		if (countAsEviction)
			_evictions += count;
		else
			_releasedEntries += count;
		_entries.Clear();
		_dependents.Clear();
		_retentionOrder.Clear();
		_retentionNodes.Clear();
	}

	public bool IsDisposed
	{
		get
		{
			lock (_gate)
			{
				return _disposed;
			}
		}
	}

	private sealed class PinLease(QuerySnapshot snapshot) : IDisposable
	{
		private int _disposed;

		public void Dispose()
		{
			if (Interlocked.Exchange(ref _disposed, 1) == 0)
			{
				snapshot.ReleasePin();
			}
		}
	}

	internal long EstimateRetainedBytes()
	{
		long bytes = 128;
		foreach (var pair in _entries)
		{
			bytes += 256 + (pair.Key.Key is string key ? key.Length * 2L : 32L);
			bytes += pair.Value.Dependencies.Count * 32L;
			bytes += (pair.Value.Value is string value ? value.Length * 2L : 0L);
			foreach (var diagnostic in pair.Value.Diagnostics)
				bytes += 64 + diagnostic.FilePath.Length * 2L + diagnostic.Id.Length * 2L + diagnostic.Message.Length * 2L;
		}

		return bytes;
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
			_inFlight++;
			var started = System.Diagnostics.Stopwatch.GetTimestamp();
			_operationStarted = started;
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
			catch (OperationCanceledException)
			{
				_cancellations++;
				var family = _families.GetValueOrDefault(request.Name);
				_families[request.Name] = family with { Cancellations = family.Cancellations + 1 };
				ObserveRuntime("semantic.query.cancelled", "cancelled", request.Name, 1);
				throw;
			}
			finally
			{
				_inFlight--;
				_executing = false;
				_totalEvaluationTicks += Math.Max(0, System.Diagnostics.Stopwatch.GetTimestamp() - started);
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
				return new QueryStatistics(_hits, _computations, _reuses, _entries.Count)
				{
					Evictions = _evictions,
					Invalidations = _invalidations,
					ValidationMisses = _validationMisses,
					Cycles = _cycles,
					Cancellations = _cancellations,
					ReleasedEntries = _releasedEntries,
					RetainedBytes = EstimateRetainedBytes(),
					InFlight = _inFlight,
				};
			}
		}
	}

	public QueryObservabilityStatistics Observability
	{
		get
		{
			lock (_gate)
			{
				return new QueryObservabilityStatistics(_hits, _computations, _reuses, _invalidations, _validationMisses, _cycles,
					_cancellations, _evictions, _releasedEntries, EstimateRetainedBytes(), _inFlight, _totalEvaluationTicks);
			}
		}
	}

	internal void RecordCycle(QueryRequest request)
	{
		_cycles++;
		var family = _families.GetValueOrDefault(request.Name);
		_families[request.Name] = family with { Cycles = family.Cycles + 1 };
		ObserveRuntime("semantic.query.cycle", "detected", request.Name, 1);
	}

	internal void RecordValidationMiss(QueryRequest request)
	{
		_validationMisses++;
		var family = _families.GetValueOrDefault(request.Name);
		_families[request.Name] = family with { ValidationMisses = family.ValidationMisses + 1 };
		ObserveRuntime("semantic.query.validation-miss", "rejected", request.Name, 1);
	}

	/// <summary>
	/// Applies the enforced per-family reuse contract to an ancestor candidate before dependency
	/// validation. The complete result must be an immutable value with matching full-value
	/// evidence, and diagnostic origins must be remapped by the family. Any ambiguity or leakage
	/// is a reuse miss and recomputes safely.
	/// </summary>
	internal QueryEntry? ApplyReuseContract(QueryRequest request, QueryEntry candidate)
	{
		var contract = request.ReuseContract;
		if (contract is null || !HasVerifiedEvidence(candidate))
		{
			RecordValidationMiss(request);
			return null;
		}

		try
		{
			if (contract.Validate is not null && !contract.Validate(this, candidate))
			{
				RecordValidationMiss(request);
				return null;
			}

			var current = candidate;
			if (contract.Remap is not null)
			{
				var remapped = contract.Remap(this, current);
				if (remapped is null)
				{
					RecordValidationMiss(request);
					return null;
				}

				if (!QueryValueInspector.IsImmutableValueOnly(remapped.Value, out _))
				{
					RecordValidationMiss(request);
					return null;
				}

				var evidence = remapped.Evidence is not null && remapped.Evidence.Matches(remapped.Value)
					? remapped.Evidence
					: QueryResultEvidence.Create(remapped.Value);
				current = remapped with { Evidence = evidence };
			}

			if (current.Diagnostics.Count > 0)
			{
				if (!request.DiagnosticsRevisionIndependent || contract.RemapDiagnostic is null)
				{
					RecordValidationMiss(request);
					return null;
				}

				var diagnostics = new List<QueryDiagnostic>(current.Diagnostics.Count);
				foreach (var diagnostic in current.Diagnostics)
				{
					var remappedDiagnostic = contract.RemapDiagnostic(this, request, diagnostic);
					if (remappedDiagnostic is null)
					{
						RecordValidationMiss(request);
						return null;
					}

					diagnostics.Add(remappedDiagnostic);
				}

				current = current with { Diagnostics = Array.AsReadOnly(diagnostics.ToArray()) };
			}

			return current;
		}
		catch (QueryReuseRejectedException)
		{
			RecordValidationMiss(request);
			return null;
		}
	}

	/// <summary>
	/// Proves that a candidate value is value-only and that its stored evidence matches the
	/// complete current value rather than a colliding hash alone.
	/// </summary>
	private static bool HasVerifiedEvidence(QueryEntry entry)
	{
		if (!QueryValueInspector.IsImmutableValueOnly(entry.Value, out _))
			return false;

		return entry.Evidence is not null && entry.Evidence.Matches(entry.Value);
	}

	private void ObserveRuntime(string eventName, string outcome, long count, int entries, long bytes)
	{
		try
		{
			if (!_observer.IsEnabled(CompilerEventKind.Phase, DiagnosticDetail.L1))
				return;

			_observer.Emit(new CompilerEvent
			{
				Event = eventName,
				Stage = "semantic.query",
				Kind = CompilerEventKind.Phase,
				Detail = DiagnosticDetail.L1,
				Outcome = outcome,
				Attributes =
				[
					new("count", count.ToString(System.Globalization.CultureInfo.InvariantCulture)),
					new("entries", entries.ToString(System.Globalization.CultureInfo.InvariantCulture)),
					new("retainedBytes", bytes.ToString(System.Globalization.CultureInfo.InvariantCulture)),
					new("inFlight", _inFlight.ToString(System.Globalization.CultureInfo.InvariantCulture)),
				],
			});
		}
		catch (Exception)
		{
			// Observation is not part of semantic evaluation.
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
	/// Applies bounded retention only between root demands and only when no live pin holds the
	/// snapshot's results. Warm and Cold modes evict the oldest unreferenced roots first, then
	/// their now-unreferenced dependencies, until entry and byte budgets are met. A surviving
	/// entry therefore never refers to an evicted dependency stamp. Uncached mode still drops
	/// the complete one-transaction graph after each root, and input versions plus previously
	/// returned immutable values remain unchanged in every mode.
	/// </summary>
	private void TrimPublishedEntries()
	{
		if (_pinCount > 0)
		{
			return;
		}

		if (Mode == QueryCacheMode.Uncached)
		{
			ReleaseRetainedEntries(countAsEviction: true);
			return;
		}

		if (_entries.Count <= _limits.MaxRetainedEntries
			&& EstimateRetainedBytes() <= _limits.MaxRetainedBytes)
		{
			return;
		}

		while (_entries.Count > _limits.MaxRetainedEntries
			|| EstimateRetainedBytes() > _limits.MaxRetainedBytes)
		{
			if (!EvictOldestUnreferencedRoot())
				break;
		}
	}

	private bool EvictOldestUnreferencedRoot()
	{
		for (var node = _retentionOrder.First; node is not null; node = node.Next)
		{
			var request = node.Value;
			if (_dependents.TryGetValue(request, out var readers) && readers.Count > 0)
				continue;

			EvictEntry(request);
			return true;
		}

		return false;
	}

	private void EvictEntry(QueryRequest request)
	{
		if (!_entries.Remove(request, out var entry))
			return;

		RemoveRetention(request);
		foreach (var dependency in entry.Dependencies)
		{
			if (!_dependents.TryGetValue(dependency.Key, out var readers))
				continue;

			readers.Remove(request);
			if (readers.Count == 0)
			{
				_dependents.Remove(dependency.Key);
			}
		}

		_evictions++;
	}

	private void TouchRetention(QueryRequest request)
	{
		if (!_retentionNodes.TryGetValue(request, out var node))
			return;

		_retentionOrder.Remove(node);
		_retentionOrder.AddLast(node);
	}

	private void RemoveRetention(QueryRequest request)
	{
		if (!_retentionNodes.Remove(request, out var node))
			return;

		_retentionOrder.Remove(node);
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
		TouchRetention(request);
		var statistics = _families.GetValueOrDefault(request.Name);
		_families[request.Name] = statistics with { Hits = statistics.Hits + 1 };
		Observe(request, "hit", entry, entry.Dependencies.Count);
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
		var evidence = request.Reusable ? QueryResultEvidence.Create(value) : null;
		var entry = new QueryEntry(value, stamp, reads, status, Array.AsReadOnly(diagnostics.Distinct().ToArray()), evidence);
		_entries.Add(request, entry);
		_retentionNodes.Add(request, _retentionOrder.AddLast(request));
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

		Observe(request, reused ? "reuse" : "computed", entry, reads.Count);
		return entry;
	}

	private static string GetResultCategory(QueryResultStatus status) => status switch
	{
		QueryResultStatus.Success => "success",
		QueryResultStatus.Dependent => "dependent",
		QueryResultStatus.SemanticError => "semantic_error",
		QueryResultStatus.Unsupported => "unsupported",
		_ => "unknown",
	};

	private static long ElapsedMicroseconds(long started)
	{
		var ticks = Math.Max(0, System.Diagnostics.Stopwatch.GetTimestamp() - started);
		return ticks * 1_000_000 / System.Diagnostics.Stopwatch.Frequency;
	}

	/// <summary>
	/// Emits only family, work counters, result category and retention counts, never source text
	/// or query keys. Disabled observers cause no payload construction and a defective observer
	/// cannot affect query publication or semantic output.
	/// </summary>
	private void Observe(QueryRequest request, string outcome, QueryEntry entry, int dependencies)
	{
		ObserveRuntime("semantic.query.completed", outcome, request.Name, 1, GetResultCategory(entry.Status), dependencies);
	}

	private void ObserveRuntime(string eventName, string outcome, string family, long count,
		string? resultCategory = null, int? dependencyCount = null)
	{
		try
		{
			if (!_observer.IsEnabled(CompilerEventKind.Phase, DiagnosticDetail.L1))
				return;

			var stats = _families.GetValueOrDefault(family);
			var attributes = new List<KeyValuePair<string, string>>(15)
			{
				new("family", family),
				new("count", count.ToString(System.Globalization.CultureInfo.InvariantCulture)),
				new("entries", _entries.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)),
				new("retainedBytes", EstimateRetainedBytes().ToString(System.Globalization.CultureInfo.InvariantCulture)),
				new("inFlight", _inFlight.ToString(System.Globalization.CultureInfo.InvariantCulture)),
				new("familyHits", stats.Hits.ToString(System.Globalization.CultureInfo.InvariantCulture)),
				new("familyMisses", stats.Misses.ToString(System.Globalization.CultureInfo.InvariantCulture)),
				new("familyRecomputes", stats.Recomputed.ToString(System.Globalization.CultureInfo.InvariantCulture)),
				new("familyReuses", stats.Reuses.ToString(System.Globalization.CultureInfo.InvariantCulture)),
				new("familyInvalidations", stats.Invalidations.ToString(System.Globalization.CultureInfo.InvariantCulture)),
				new("familyCycles", stats.Cycles.ToString(System.Globalization.CultureInfo.InvariantCulture)),
				new("familyCancellations", stats.Cancellations.ToString(System.Globalization.CultureInfo.InvariantCulture)),
				new("familyValidationMisses", stats.ValidationMisses.ToString(System.Globalization.CultureInfo.InvariantCulture)),
			};

			if (resultCategory is not null)
			{
				attributes.Add(new("resultCategory", resultCategory));
			}

			if (dependencyCount is int dependencies)
			{
				attributes.Add(new("dependencyCount", dependencies.ToString(System.Globalization.CultureInfo.InvariantCulture)));
			}

			_observer.Emit(new CompilerEvent
			{
				Event = eventName,
				Stage = "semantic.query",
				Kind = CompilerEventKind.Phase,
				Detail = DiagnosticDetail.L1,
				Outcome = outcome,
				ElapsedUs = _executing ? ElapsedMicroseconds(_operationStarted) : null,
				Attributes = attributes,
			});
		}
		catch (Exception)
		{
			// Observation is not part of semantic evaluation.
		}
	}
}
