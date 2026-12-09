using System.Threading;

namespace Cvolo.Analysis.Queries;

/// <summary>
/// Collects actual reads for one evaluation. Contexts are valid only during their callback.
/// </summary>
internal sealed class QueryContext(QueryExecution execution, Dictionary<object, object> reads)
{
	private bool _active = true;

	public T Read<T>(QueryInput<T> input)
	{
		CheckCancellation();
		var entry = execution.Snapshot.Inputs.Read(input);
		reads[input] = entry.Stamp;
		return (T)entry.Value!;
	}

	public TResult Require<TKey, TResult>(QueryDefinition<TKey, TResult> definition, TKey key) where TKey : notnull
	{
		CheckCancellation();
		var request = definition.Request(key);
		var entry = execution.Get(request);
		reads[request] = entry.Stamp;
		return (TResult)entry.Value!;
	}

	public void CheckCancellation()
	{
		if (!_active)
			throw new InvalidOperationException("The query context has expired.");

		execution.CheckCancellation();
	}

	internal void Close()
	{
		_active = false;
	}
}

/// <summary>
/// An actual unresolved dependency cycle, distinct from speculative validation recursion.
/// Domain callers must translate this into their own semantic diagnostic where appropriate.
/// </summary>
internal sealed class QueryCycleException(string chain) : InvalidOperationException(chain)
{
}

/// <summary>
/// Executes one request chain. Failed validation and failed evaluation never publish
/// their collectors. A validation-only cycle unwinds to its owning validation frame.
/// </summary>
internal sealed class QueryExecution(QuerySnapshot snapshot, CancellationToken cancellation)
{
	private readonly List<Frame> _active = new();

	internal QuerySnapshot Snapshot { get; } = snapshot;

	internal void CheckCancellation()
	{
		cancellation.ThrowIfCancellationRequested();
	}

	internal QueryEntry Get(QueryRequest request)
	{
		CheckCancellation();
		var index = _active.FindIndex(frame => frame.Request.Equals(request));
		if (index >= 0)
		{
			var validating = _active.Skip(index).FirstOrDefault(frame => frame.Validating);
			if (validating is not null)
				throw new ValidationCycleException(validating);

			var chain = _active.Skip(index).Select(frame => frame.Request).Append(request);
			throw new QueryCycleException(string.Join(" -> ", chain));
		}

		if (Snapshot.TryGet(request, out var existing))
			return existing;

		var frame = new Frame(request);
		_active.Add(frame);

		try
		{
			frame.Validating = true;
			var candidate = Snapshot.FindCandidate(request);
			if (candidate is not null)
			{
				var validationReads = new Dictionary<object, object>();
				try
				{
					if (Validate(candidate, validationReads))
					{
						CheckCancellation();
						return Snapshot.Publish(request, candidate.Value, candidate.Stamp, validationReads, reused: true);
					}
				}
				catch (ValidationCycleException exception) when (ReferenceEquals(exception.Owner, frame))
				{
					// The old edge is not evidence of a cycle in the current program.
				}
			}

			frame.Validating = false;
			var reads = new Dictionary<object, object>();
			var context = new QueryContext(this, reads);

			try
			{
				var value = request.Evaluate(context);
				CheckCancellation();
				return Snapshot.Publish(request, value, new object(), reads, reused: false);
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

	private bool Validate(QueryEntry candidate, Dictionary<object, object> reads)
	{
		foreach (var dependency in candidate.Dependencies)
		{
			CheckCancellation();
			object stamp;
			if (dependency.Key is QueryRequest request)
			{
				stamp = Get(request).Stamp;
			}
			else
			{
				if (!Snapshot.Inputs.TryRead(dependency.Key, out var input))
					return false;

				stamp = input.Stamp;
			}

			if (!ReferenceEquals(stamp, dependency.Stamp))
				return false;

			reads.Add(dependency.Key, stamp);
		}

		return true;
	}

	private sealed class Frame(QueryRequest request)
	{
		public QueryRequest Request { get; } = request;
		public bool Validating { get; set; }
	}

	private sealed class ValidationCycleException(Frame owner) : Exception
	{
		public Frame Owner { get; } = owner;
	}
}
