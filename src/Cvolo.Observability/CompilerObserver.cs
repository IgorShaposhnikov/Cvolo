using Cvolo.Observability.Abstractions;

namespace Cvolo.Observability;

/// <summary>
/// Runtime observer: mode-gated, allocation-free when disabled, monotonic stamps,
/// non-blocking bounded queue, never throws into business logic.
/// Mode switches take effect for subsequent events without restart;
/// events already emitted keep the recordingEpoch in force at emit time.
/// </summary>
public sealed class CompilerObserver : ICompilerObserver
{
	/// <summary>
	/// Identity and lifecycle identifiers stamped into emitted events.
	/// </summary>
	private readonly ObservabilityIdentity _identity;

	/// <summary>
	/// Clock supplying wall and monotonic timestamps.
	/// </summary>
	private readonly IObservabilityClock _clock;

	/// <summary>
	/// Allocator for process-local event sequence numbers.
	/// </summary>
	private readonly SequenceAllocator _sequences;

	/// <summary>
	/// Bounded queue receiving stamped events.
	/// </summary>
	private readonly BoundedEventQueue _queue;

	/// <summary>
	/// Optional catalog used to validate emitted events.
	/// </summary>
	private readonly EventCatalog? _catalog;

	/// <summary>
	/// Current recording mode.
	/// </summary>
	private volatile ObservabilityMode _mode;

	/// <summary>
	/// Highest diagnostic detail accepted in the current mode.
	/// </summary>
	private volatile DiagnosticDetail _maxDetail;

	/// <summary>
	/// Atomic counter used to allocate operation identifiers.
	/// </summary>
	private long _operationCounter;

	/// <summary>
	/// Count of observer faults swallowed during emission.
	/// </summary>
	private long _internalFaults;

	/// <summary>
	/// Creates an observer from runtime options, generating the identity, clock, sequence
	/// allocator, and bounded queue when callers do not supply them.
	/// </summary>
	/// <param name="options">
	/// Runtime options that define the emitter identity, initial mode, and queue capacity.
	/// </param>
	/// <param name="identity">
	/// Optional shared identity; when absent, one is created from <paramref name="options"/>.
	/// </param>
	/// <param name="clock">
	/// Optional monotonic/wall clock; when absent, a system clock is created.
	/// </param>
	/// <param name="queue">
	/// Optional shared queue; when absent, a bounded queue is created from the options.
	/// </param>
	/// <param name="catalog">
	/// Optional event catalog used for validation counters.
	/// </param>
	public CompilerObserver(
		ObservabilityOptions options,
		ObservabilityIdentity? identity = null,
		IObservabilityClock? clock = null,
		BoundedEventQueue? queue = null,
		EventCatalog? catalog = null)
	{
		ArgumentNullException.ThrowIfNull(options);
		_identity = new ObservabilityIdentity(
			options.Emitter,
			options.SessionId,
			options.ServerInstanceId);
		_clock = clock ?? new SystemObservabilityClock();
		_sequences = new SequenceAllocator();
		_queue = queue ?? new BoundedEventQueue(options.QueueCapacity);
		_catalog = catalog;
		_mode = options.Mode;
		_maxDetail = ObservabilityOptions.MaxDetailFor(options.Mode);
	}

	/// <summary>
	/// Identity and lifecycle ids written into every emitted event.
	/// </summary>
	public ObservabilityIdentity Identity
	{
		get => _identity;
	}

	/// <summary>
	/// Attached catalog, when validation counters are enabled (health metrics).
	/// </summary>
	public EventCatalog? Catalog
	{
		get => _catalog;
	}

	/// <summary>
	/// Current recording mode; mode switches affect subsequent emissions.
	/// </summary>
	public ObservabilityMode Mode
	{
		get => _mode;
	}

	/// <summary>
	/// Bounded queue shared by the observer, writer, and diagnostics.
	/// </summary>
	public BoundedEventQueue Queue
	{
		get => _queue;
	}

	/// <summary>
	/// Observer self-faults swallowed during emission, exposed as a health metric.
	/// </summary>
	public long InternalFaults
	{
		get => Interlocked.Read(ref _internalFaults);
	}

	/// <summary>
	/// Checks the cheap mode and detail gate without allocating or formatting.
	/// </summary>
	public bool IsEnabled(CompilerEventKind kind, DiagnosticDetail detail)
	{
		// Cheap gate: no allocation, no formatting.
		if (_mode == ObservabilityMode.Off)
			return false;

		return detail <= _maxDetail;
	}

	/// <summary>
	/// Switches recording mode at runtime and bumps the recording epoch.
	/// Emits <c>recording.mode_changed</c> (P0) so the transition itself is traceable;
	/// the writer turns an epoch change into <c>recording.cutoff</c>.
	/// </summary>
	public void SetMode(ObservabilityMode mode)
	{
		var previous = _mode;
		if (previous == mode)
			return;

		var previousEpoch = _identity.TransitionRecordingEpoch(_identity.RecordingEpoch + 1);
		_maxDetail = ObservabilityOptions.MaxDetailFor(mode);
		_mode = mode;

		// The transition itself is always recorded when coming from or going to an
		// enabled mode — including into Off, so an active recording ends traceably.
		EmitLifecycle(new CompilerEvent
		{
			Event = "recording.mode_changed",
			Kind = CompilerEventKind.Lifecycle,
			Detail = DiagnosticDetail.L0,
			Priority = EventPriority.P0,
			Outcome = mode.ToString().ToLowerInvariant(),
			Attributes =
			[
				new KeyValuePair<string, string>("previousMode", previous.ToString().ToLowerInvariant()),
				new KeyValuePair<string, string>("newMode", mode.ToString().ToLowerInvariant()),
				new KeyValuePair<string, string>("previousEpoch", previousEpoch.ToString()),
				new KeyValuePair<string, string>("epoch", _identity.RecordingEpoch.ToString()),
			],
		});
	}

	/// <summary>
	/// Creates a tracked operation scope and emits its started event when the mode/detail
	/// gate is open; failures fall back to the noop scope without escaping.
	/// </summary>
	public IOperationScope BeginOperation(in OperationStart start)
	{
		if (!IsEnabled(start.Kind, start.Detail))
			return NoopOperationScope.Instance;

		try
		{
			var operationId = start.OperationId ?? NextOperationId();
			var scope = new OperationScope(this, operationId, start);
			var started = new CompilerEvent
			{
				Event = start.Event,
				Kind = start.Kind,
				Detail = start.Detail,
				Priority = start.Priority,
				Stage = start.Stage,
				Outcome = "started",
				OperationId = operationId,
				ParentOperationId = start.ParentOperationId,
				RequestUid = start.RequestUid,
				RpcRequestId = start.RpcRequestId,
				AnalysisId = start.AnalysisId,
				SnapshotId = start.SnapshotId,
				DocumentSessionId = start.DocumentSessionId,
				DocumentVersion = start.DocumentVersion,
				Attributes = start.Attributes,
			};

			Emit(started);

			return scope;
		}
		catch (Exception)
		{
			// Instrumentation must never break business logic.
			Interlocked.Increment(ref _internalFaults);

			return NoopOperationScope.Instance;
		}
	}

	/// <summary>
	/// Counts catalog violations, privacy-projects, stamps, and enqueues one mode-gated
	/// event; sink failures are swallowed and counted instead of escaping.
	/// </summary>
	public void Emit(in CompilerEvent value)
	{
		if (!IsEnabled(value.Kind, value.Detail))
			return;

		try
		{
			_catalog?.CountViolations(value);

			// Strip sensitive metadata *before* the bounded collector sees it.
			// This is a bounded projection of already-materialized attributes;
			// Off mode returns above without inspecting the payload.
			// Monotonic stamp + non-blocking enqueue, no disk I/O.
			_queue.TryEnqueue(StampEvent(value));
		}
		catch (Exception)
		{
			// Sink failures are recorded best-effort and never rethrown.
			Interlocked.Increment(ref _internalFaults);
		}
	}

	/// <summary>
	/// Measures monotonic elapsed microseconds since a prior timestamp on the observer's
	/// clock frequency.
	/// </summary>
	internal long ElapsedUs(long startTimestamp)
	{
		return TicksToUs(_clock.Timestamp - startTimestamp, _clock.Frequency);
	}

	/// <summary>
	/// Returns the observer clock's current monotonic timestamp for scope start capture.
	/// </summary>
	internal long ClockTimestamp()
	{
		return _clock.Timestamp;
	}

	/// <summary>
	/// Span terminals bypass the mode gate: a scope opened while enabled must close honestly.
	/// </summary>
	internal void EmitTerminal(string eventName, in CompilerEvent terminal)
	{
		EmitLifecycle(terminal);
	}

	/// <summary>
	/// Lifecycle emit: bypasses the mode gate (so transitions are never lost) but keeps queue/health semantics.
	/// </summary>
	public void EmitLifecycle(in CompilerEvent value)
	{
		try
		{
			_queue.TryEnqueue(StampEvent(value));
		}
		catch (Exception)
		{
			Interlocked.Increment(ref _internalFaults);
		}
	}

	/// <summary>
	/// Projects sensitive fields and stamps sequence, clock, and recording epoch in the
	/// same order for both normal and lifecycle emission paths.
	/// </summary>
	/// <remarks>
	/// Projection precedes stamping so the stored event and its sequence/timestamps are
	/// accepted atomically as one immutable snapshot.
	/// </remarks>
	private StampedEvent StampEvent(in CompilerEvent value)
	{
		var projected = EventPrivacyFilter.Project(value);

		return new StampedEvent(
			projected,
			_sequences.Next(),
			timestampUtcTicks: _clock.UtcNowTicks,
			monotonicTicks: _clock.Timestamp,
			recordingEpoch: _identity.RecordingEpoch
		);
	}

	/// <summary>
	/// Converts monotonic ticks to microseconds on the given clock frequency (never via
	/// UTC).
	/// </summary>
	public static long TicksToUs(long ticks, long frequency)
	{
		return frequency <= 0 ? 0 : checked(ticks * 1_000_000L / frequency);
	}

	/// <summary>
	/// Allocates the next process-local operation identifier from an atomic counter.
	/// </summary>
	private string NextOperationId()
	{
		return $"op-{Interlocked.Increment(ref _operationCounter)}";
	}
}
