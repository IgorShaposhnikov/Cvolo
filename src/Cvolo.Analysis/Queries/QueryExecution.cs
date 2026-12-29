namespace Cvolo.Analysis.Queries;

/// <summary>
/// Collects actual reads for one evaluation. Contexts are valid only during their callback.
/// </summary>
internal sealed class QueryContext(QueryExecution execution, QueryRequest request, Dictionary<object, object> reads)
{
	private bool _active = true;
	private readonly List<QueryDiagnostic> _diagnostics = [];
	internal QueryResultStatus Status { get; private set; } = QueryResultStatus.Success;

	internal IReadOnlyList<QueryDiagnostic> Diagnostics
	{
		get => _diagnostics;
	}

	/// <summary>
	/// Reads a required typed input and records its stamp as an observation for
	/// the current evaluation.
	/// </summary>
	/// <param name="input">
	/// The typed input key demanded by the query.
	/// </param>
	/// <returns>
	/// The captured value associated with the input key.
	/// </returns>
	public T Read<T>(QueryInput<T> input)
	{
		CheckCancellation();

		if (!execution.Snapshot.Inputs.TryRead(input, out var entry))
		{
			throw new MissingQueryInputException(input.Name);
		}

		reads[input] = entry.Stamp;

		return (T)entry.Value!;
	}

	/// <summary>
	/// Records an observation only when the canonical input boundary captured the key.
	/// Direct standalone binders may not have a full workspace domain for every optional key.
	/// </summary>
	public bool TryRead<T>(QueryInput<T> input, out T value)
	{
		CheckCancellation();

		if (!execution.Snapshot.Inputs.TryRead(input, out var entry))
		{
			value = default!;

			return false;
		}

		reads[input] = entry.Stamp;
		value = (T)entry.Value!;

		return true;
	}

	/// <summary>
	/// Requires a dependency query and returns its value after recording the
	/// resolved dependency stamp.
	/// </summary>
	/// <param name="definition">
	/// The query family definition to evaluate.
	/// </param>
	/// <param name="key">
	/// The family-specific logical key to resolve.
	/// </param>
	/// <returns>
	/// The resolved value of the dependency result.
	/// </returns>
	public TResult Require<TKey, TResult>(QueryDefinition<TKey, TResult> definition, TKey key) where TKey : notnull
	{
		return RequireResult(definition, key).Value;
	}

	/// <summary>
	/// Demands a dependency's complete result. Diagnostic propagation is explicit
	/// so rejecting a speculative overload cannot leak its diagnostics.
	/// </summary>
	public QueryResult<TResult> RequireResult<TKey, TResult>(QueryDefinition<TKey, TResult> definition, TKey key) where TKey : notnull
	{
		CheckCancellation();

		var request = definition.Request(key);
		var entry = execution.Get(request);
		reads[request] = entry.Stamp;

		return entry.AsResult<TResult>();
	}

	/// <summary>
	/// Reports a diagnostic into this computation only. Failed or cancelled
	/// evaluations never publish the collector.
	/// </summary>
	public void Report(QueryDiagnostic diagnostic)
	{
		CheckCancellation();

		_diagnostics.Add(diagnostic);
	}

	/// <summary>
	/// Imports the immutable output and actual observations of a completed
	/// binding-stage producer. No producer callback survives in a query key.
	/// </summary>
	public T ReadPrepared<T>()
	{
		CheckCancellation();

		var prepared = execution.ReadPrepared(request);

		foreach (var dependency in prepared.Reads)
		{
			CheckCancellation();
			// Uncached root demands deliberately discard their publications.
			// The same logical query may therefore be computed more than once
			// with different stamps while a builder observes unchanged inputs.
			// All flattened input observations still require exact agreement.
			var isTransientQuery = execution.Snapshot.Mode == QueryCacheMode.Uncached && dependency.Key is QueryRequest;
			if (!isTransientQuery)
			{
				var hasPrevious = reads.TryGetValue(dependency.Key, out var previous);
				if (hasPrevious && !ReferenceEquals(previous, dependency.Stamp))
				{
					throw new StalePreparedQueryException();
				}
			}

			if (!execution.Snapshot.IsCurrentObservation(dependency))
			{
				throw new StalePreparedQueryException();
			}

			reads[dependency.Key] = dependency.Stamp;
		}

		SetStatus(prepared.Status);

		return (T)prepared.Value!;
	}

	/// <summary>
	/// Updates the result availability status after importing a prepared result.
	/// </summary>
	public void SetStatus(QueryResultStatus status)
	{
		CheckCancellation();

		Status = status;
	}

	/// <summary>
	/// Ensures the context is still active and the owning execution has not been
	/// cancelled before performing query work.
	/// </summary>
	public void CheckCancellation()
	{
		if (!_active)
		{
			throw new InvalidOperationException("The query context has expired.");
		}

		execution.CheckCancellation();
	}

	/// <summary>
	/// Marks the context expired so later operations on it fail explicitly.
	/// </summary>
	internal void Close()
	{
		_active = false;
	}
}

/// <summary>
/// A historical child may require an input that the current binding stage has not captured.
/// Fresh evaluation still treats a missing required input as an internal contract violation.
/// </summary>
internal sealed class MissingQueryInputException(string name) : InvalidOperationException($"Semantic query input '{name}' has not been captured.")
{
}

/// <summary>
/// A staged result is not currently available. This is a reuse miss,
/// not a semantic error, and never publishes an entry.
/// </summary>
internal sealed class PreparedQueryUnavailableException : InvalidOperationException
{
}

/// <summary>
/// The staged builder observed incompatible or obsolete dependency versions.
/// Unlike an explicitly unsupported semantic result, this incomplete transfer
/// must not publish a query entry or its partial dependency collector.
/// </summary>
internal sealed class StalePreparedQueryException : InvalidOperationException
{
}

/// <summary>
/// An actual unresolved dependency cycle, distinct from speculative validation recursion.
/// </summary>
internal sealed class QueryCycleException(string chain) : InvalidOperationException(chain)
{
}

/// <summary>
/// Resource exhaustion is distinct from cancellation and an invalid semantic program.
/// </summary>
internal sealed class QueryBudgetExceededException(string message) : InvalidOperationException(message)
{
}

/// <summary>
/// Initial configurable runtime safeguards, not limits on Cvolo type or generic arity.
/// </summary>
internal sealed record QueryLimits(int MaxDepth = 512, int MaxWork = 1_000_000, int MaxRetainedEntries = 32768, long MaxRetainedBytes = 64L * 1024 * 1024);

/// <summary>
/// Executes one request chain. Failed validation and failed evaluation never publish
/// their collectors. A validation-only cycle unwinds to its owning validation frame.
/// </summary>
internal sealed class QueryExecution(QuerySnapshot snapshot, CancellationToken cancellation, QueryLimits limits, PreparedQueryValue? prepared = null)
{
	private readonly List<Frame> _active = new();
	private int _work;

	internal QuerySnapshot Snapshot { get; } = snapshot;

	/// <summary>
	/// Returns the prepared builder value only when it belongs to the exact
	/// requested query.
	/// </summary>
	internal PreparedQueryValue ReadPrepared(QueryRequest request)
	{
		if (prepared is null || !prepared.Request.Equals(request))
		{
			throw new PreparedQueryUnavailableException();
		}

		return prepared;
	}

	/// <summary>
	/// Propagates cancellation to the owning snapshot demand.
	/// </summary>
	internal void CheckCancellation()
	{
		cancellation.ThrowIfCancellationRequested();
	}

	/// <summary>
	/// Charges actual demand and dependency validation work rather than language arity.
	/// Resource exhaustion aborts the request without publishing an artificial semantic result.
	/// </summary>
	private void ChargeWork()
	{
		CheckCancellation();

		if (_work >= limits.MaxWork)
		{
			throw new QueryBudgetExceededException("Semantic query work budget exhausted.");
		}

		_work++;
	}

	/// <summary>
	/// Executes or reuses the entry for one request while maintaining the active
	/// dependency chain and validation state.
	/// </summary>
	internal QueryEntry Get(QueryRequest request)
	{
		ChargeWork();

		var index = _active.FindIndex(frame => frame.Request.Equals(request));
		if (index >= 0)
		{
			var validating = _active
				.Skip(index)
				.FirstOrDefault(frame => frame.Validating);
			if (validating is not null)
			{
				throw new ValidationCycleException(validating);
			}

			var chain = _active
				.Skip(index)
				.Select(frame => frame.Request)
				.Append(request);
			Snapshot.RecordCycle(request);

			throw new QueryCycleException(string.Join(" -> ", chain));
		}

		if (Snapshot.TryGet(request, out var existing))
		{
			return existing;
		}

		if (_active.Count >= limits.MaxDepth)
		{
			throw new QueryBudgetExceededException("Semantic query dependency depth budget exhausted.");
		}

		var frame = new Frame(request);
		_active.Add(frame);

		try
		{
			frame.Validating = true;
			var candidate = Snapshot.FindCandidate(request);
			candidate = candidate is null ? null : Snapshot.ApplyReuseContract(request, candidate);

			if (candidate is not null)
			{
				var validationReads = new Dictionary<object, object>();
				var validated = false;

				try
				{
					validated = Validate(candidate, validationReads);

					if (validated && prepared is not null && prepared.Request.Equals(request))
					{
						validated = QueryResultEquality.AreEqual(
							candidate.Value,
							candidate.Status,
							candidate.Diagnostics,
							prepared.Value,
							prepared.Status,
							[]);
					}

					if (validated)
					{
						CheckCancellation();

						return Snapshot.Publish(
							request,
							candidate.Value,
							candidate.Stamp,
							validationReads,
							candidate.Status,
							candidate.Diagnostics,
							reused: true);
					}
				}
				catch (ValidationCycleException exception) when (ReferenceEquals(exception.Owner, frame))
				{
					// The old edge is not evidence of a cycle in the current program.
				}
				catch (MissingQueryInputException)
				{
					// Historical dependencies can refer to inputs captured only on the
					// previous branch. Fresh evaluation decides which current inputs it needs.
				}
				catch (PreparedQueryUnavailableException)
				{
					// A historical staged producer cannot run against a new builder.
					// Its consumer must obtain the current result before publication.
				}
				finally
				{
					if (!validated)
					{
						Snapshot.RecordValidationMiss(request);
					}
				}
			}

			frame.Validating = false;
			var reads = new Dictionary<object, object>();
			var context = new QueryContext(this, request, reads);

			try
			{
				var value = request.Evaluate(context);
				CheckCancellation();

				return Snapshot.Publish(
					request,
					value,
					new object(),
					reads,
					context.Status,
					context.Diagnostics,
					reused: false);
			}
			finally
			{
				context.Close();
			}
		}
		finally
		{
			_active.RemoveAt(_active.Count - 1);
		}
	}

	/// <summary>
	/// Validates candidate dependencies against the current snapshot inputs and
	/// resolves reusable child requests in their original observation order.
	/// </summary>
	private bool Validate(QueryEntry candidate, Dictionary<object, object> reads)
	{
		foreach (var dependency in candidate.Dependencies)
		{
			ChargeWork();

			object stamp;

			if (dependency.Key is QueryRequest request)
			{
				// The historical request may retain an arena-local key or callback.
				// Never execute it in the current revision to test its validity.
				// Recompute the parent, which must demand current dependencies.
				if (!request.Reusable)
				{
					return false;
				}

				stamp = Get(request).Stamp;
			}
			else
			{
				if (!Snapshot.Inputs.TryRead(dependency.Key, out var input))
				{
					return false;
				}

				stamp = input.Stamp;
			}

			if (!ReferenceEquals(stamp, dependency.Stamp))
			{
				return false;
			}

			reads.Add(dependency.Key, stamp);
		}

		return true;
	}

	/// <summary>
	/// Tracks one active request frame during dependency resolution.
	/// </summary>
	private sealed class Frame(QueryRequest request)
	{
		public QueryRequest Request { get; } = request;
		public bool Validating { get; set; }
	}

	/// <summary>
	/// Signals a validation-only recursion edge that unwinds to its owning frame.
	/// </summary>
	private sealed class ValidationCycleException(Frame owner) : Exception
	{
		public Frame Owner { get; } = owner;
	}
}
