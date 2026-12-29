using Cvolo.Observability.Abstractions;

namespace Cvolo.Compiler.Tooling.Internal;

/// <summary>
/// A lazily-computed value that reports how consumers discovered it (Â§19.1.7 lazy lifecycle):
/// which consumer started the computation, which consumers blocked on the in-flight one,
/// which consumers reused the completed value, and which consumers re-observed a cached
/// failure. The computation itself keeps <see cref="Lazy{T}"/> semantics exactly â€” execution
/// and publication by a single winner, cached exceptions â€” observability never changes
/// semantics. Disabled recording does not emit events or allocate diagnostic payloads.
/// A first access while disabled still tracks the computation state so a later transition
/// to detailed recording cannot invent a new computation (Â§56, OBS-AUD-002).
/// </summary>
internal sealed class ObservedLazy<T>
{
	/// <summary>
	/// The state value for a lazy computation that has not started.
	/// </summary>
	private const int StateEmpty = 0;

	/// <summary>
	/// The state value for a lazy computation currently owned by one winner.
	/// </summary>
	private const int StateComputing = 1;

	/// <summary>
	/// The state value for a lazy computation that completed successfully.
	/// </summary>
	private const int StateCompleted = 2;

	/// <summary>
	/// The state value for a lazy computation that cached a failure.
	/// </summary>
	private const int StateFaulted = 3;

	/// <summary>
	/// The underlying lazy value preserving runtime lazy semantics.
	/// </summary>
	private readonly Lazy<T> _inner;

	/// <summary>
	/// The guarded observer that receives lazy lifecycle events.
	/// </summary>
	private readonly ICompilerObserver _observer;

	/// <summary>
	/// The domain kind identifying this lazy computation.
	/// </summary>
	private readonly string _kind;

	/// <summary>
	/// The optional fallback snapshot identifier used when no owning snapshot is present.
	/// </summary>
	private readonly string? _snapshotId;

	/// <summary>
	/// The optional snapshot that owns this lazy value and supplies its current identity.
	/// </summary>
	private readonly ProjectSnapshot? _owningSnapshot;

	/// <summary>
	/// The observed computation state shared across consumers and mode transitions.
	/// </summary>
	private int _state;

	/// <summary>
	/// Wraps a lazy factory with observer reporting while preserving the underlying lazy semantics.
	/// </summary>
	/// <param name="factory">
	/// The factory invoked once to produce the value.
	/// </param>
	/// <param name="observer">
	/// The observer that receives lazy lifecycle events.
	/// </param>
	/// <param name="kind">
	/// The domain kind identifying the lazy computation.
	/// </param>
	/// <param name="snapshotId">
	/// An optional snapshot identifier used when no owning snapshot is available.
	/// </param>
	/// <param name="owningSnapshot">
	/// The optional snapshot that owns this lazy value and supplies its latest identity.
	/// </param>
	public ObservedLazy(
		Func<T> factory,
		ICompilerObserver observer,
		string kind,
		string? snapshotId,
		ProjectSnapshot? owningSnapshot = null)
	{
		ArgumentNullException.ThrowIfNull(factory);

		_inner = new Lazy<T>(factory, LazyThreadSafetyMode.ExecutionAndPublication);
		_observer = observer.Safe();
		_kind = kind;
		_snapshotId = snapshotId;
		_owningSnapshot = owningSnapshot;
	}

	/// <summary>
	/// The computed value. The first consumer runs the factory; concurrent consumers block on
	/// that winner; later consumers reuse the cached result (or rethrow the cached failure).
	/// </summary>
	public T Value
	{
		get
		{
			if (!_observer.IsEnabled(CompilerEventKind.Phase, DiagnosticDetail.L1))
			{
				return ReadWithoutEvents();
			}

			var observed = Volatile.Read(ref _state);
			if (observed == StateEmpty)
			{
				var priorState = Interlocked.CompareExchange(ref _state, StateComputing, StateEmpty);
				if (priorState == StateEmpty)
				{
					Emit("lazy.started_by_consumer", outcome: "started");

					try
					{
						var value = _inner.Value;
						Volatile.Write(ref _state, StateCompleted);

						return value;
					}
					catch
					{
						Volatile.Write(ref _state, StateFaulted);

						throw;
					}
				}
			}

			// Loser of the CAS, or a later consumer. Classification is by observed state:
			// Computing â†’ blocked on someone else's in-flight computation; Completed/Faulted
			// â†’ reuse of a cached outcome. Never guesses, never changes computation (Â§59.2).
			Emit(
				observed switch
				{
					StateCompleted => "lazy.reused_completed",
					StateFaulted => "lazy.failed_cached",
					_ => "lazy.waited_for_existing",
				},
				outcome: observed == StateFaulted ? "faulted" : null);

			return _inner.Value;
		}
	}

	/// <summary>
	/// Observe the existing Lazy without emitting. A cold disabled access must claim
	/// StateComputing before entering Lazy.Value: otherwise enabling detailed recording
	/// while that factory is running could incorrectly report a second consumer as the
	/// computation's starter. The cold CAS is performed at most once; no event payload,
	/// timestamp, or disk I/O is produced. This small state bookkeeping is necessary
	/// for truthful mode transitions, including a cached failure.
	/// </summary>
	private T ReadWithoutEvents()
	{
		var observed = Volatile.Read(ref _state);
		if (observed == StateEmpty)
		{
			Interlocked.CompareExchange(ref _state, StateComputing, StateEmpty);
		}

		try
		{
			var value = _inner.Value;

			if (observed != StateCompleted)
			{
				Volatile.Write(ref _state, StateCompleted);
			}

			return value;
		}
		catch
		{
			if (observed != StateFaulted)
			{
				Volatile.Write(ref _state, StateFaulted);
			}

			throw;
		}
	}

	/// <summary>
	/// Emits a lazy lifecycle event with the resolved snapshot-scoped operation identity.
	/// </summary>
	/// <param name="eventCode">
	/// The lifecycle event code to emit.
	/// </param>
	/// <param name="outcome">
	/// The optional operation outcome reported with the event.
	/// </param>
	private void Emit(string eventCode, string? outcome)
	{
		// Catalog requires operationId on lazy.started_by_consumer; the id names the
		// (snapshot, kind) computation â€” a real identity, not a fabricated correlation.
		// A snapshot can be created with recording off and acquire an identity later.
		// Resolve at emission time so every lazy within it uses that same identity.
		// Passing the owning snapshot adds no allocations while the recorder is off.
		var snapshotId = _owningSnapshot?.SnapshotId ?? _snapshotId;
		var operationId = snapshotId is null ? _kind : $"{snapshotId}:{_kind}";

		_observer.Emit(new CompilerEvent
		{
			Event = eventCode,
			Kind = CompilerEventKind.Phase,
			Detail = DiagnosticDetail.L1,
			Outcome = outcome,
			OperationId = eventCode == "lazy.started_by_consumer" ? operationId : null,
			SnapshotId = snapshotId,
			Attributes =
			[
				new KeyValuePair<string, string>("kind", _kind),
				new("snapshotId", snapshotId ?? string.Empty),
			],
		});
	}
}
