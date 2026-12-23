using System.Diagnostics.CodeAnalysis;

namespace Cvolo.Analysis.Dataflow;

/// <summary>
/// Shared finite-domain propagation over reachable analysis positions.
/// A missing position is unreachable; the domain supplies the join and
/// must return the previous immutable state when the join is unchanged.
/// A null join is a rejected invariant, never a successful fixed point.
/// Positions can include cleanup invocation context as well as CFG blocks.
/// </summary>
internal sealed class FlowWorklist<TPoint, TState>
	where TPoint : notnull
	where TState : class
{
	private readonly Func<TState, TState, TState?> _join;
	private readonly FlowTerminationPolicy? _policy;
	private readonly CancellationToken _cancellationToken;
	private readonly Dictionary<TPoint, TState> _states = new();
	private readonly Queue<TPoint> _pending = new();
	private readonly HashSet<TPoint> _scheduled = new();
	private int _steps;
	private FlowSolveFailure? _failure;
	private bool _joinRejected;

	/// <summary>
	/// Creates a finite worklist using the supplied domain join and optional
	/// resource limits. Exhaustion is reported explicitly through
	/// <see cref="Failure"/> and never becomes a converged state.
	/// </summary>
	internal FlowWorklist(Func<TState, TState, TState?> join, FlowTerminationPolicy? policy = null,
		CancellationToken cancellationToken = default)
	{
		_join = join;
		_policy = policy;
		_cancellationToken = cancellationToken;
	}

	internal IReadOnlyDictionary<TPoint, TState> States => _states;

	/// <summary>
	/// Explicit failure observed by this worklist, or null while usable.
	/// </summary>
	internal FlowSolveFailure? Failure => _failure;

	/// <summary>
	/// Whether the worklist has failed through cancellation, a rejected join,
	/// or an exhausted resource budget.
	/// </summary>
	internal bool IsFailed => _failure is not null;

	/// <summary>
	/// Whether the most recent propagation attempt was rejected by the
	/// domain join. A rejected merge is explicit but leaves already accepted
	/// scheduled states available for inspection.
	/// </summary>
	internal bool JoinRejected => _joinRejected;

	/// <summary>
	/// Adds a reachable incoming fact. An already scheduled position
	/// observes the most recent joined state when it is dequeued.
	/// </summary>
	internal bool TryPropagate(TPoint point, TState incoming)
	{
		if (!TryContinue(out _))
		{
			return false;
		}

		if (_states.TryGetValue(point, out var previous))
		{
			var merged = _join(previous, incoming);
			if (merged is null)
			{
				_joinRejected = true;
				return false;
			}

			_joinRejected = false;

			if (ReferenceEquals(previous, merged))
			{
				return true;
			}

			_states[point] = merged;
		}
		else
		{
			_states.Add(point, incoming);
		}

		if (_scheduled.Add(point))
		{
			_pending.Enqueue(point);
		}

		return true;
	}

	internal bool TryDequeue([MaybeNullWhen(false)] out TPoint point)
	{
		point = default;
		if (_failure is not null)
		{
			return false;
		}

		if (!_pending.TryDequeue(out point))
		{
			return false;
		}

		if (!TryContinue(out _))
		{
			point = default;
			return false;
		}

		_steps++;
		_scheduled.Remove(point);
		return true;
	}

	private bool TryContinue(out FlowSolveFailure? failure)
	{
		failure = _failure;
		if (_failure is not null)
		{
			return false;
		}

		if (_cancellationToken.IsCancellationRequested)
		{
			_failure = new FlowSolveFailure(FlowSolveStatus.Cancelled,
				"The dataflow worklist was cancelled before convergence.");
			failure = _failure;
			return false;
		}

		if (_policy?.MaxSteps is { } limit && _steps >= limit)
		{
			_failure = new FlowSolveFailure(FlowSolveStatus.BudgetExceeded,
				$"The dataflow worklist exceeded its resource budget of {limit} steps.");
			failure = _failure;
			return false;
		}

		if (_policy?.MaxIterations is { } iterations && _steps >= iterations)
		{
			_failure = new FlowSolveFailure(FlowSolveStatus.BudgetExceeded,
				$"The dataflow worklist exceeded its iteration budget of {iterations}.");
			failure = _failure;
			return false;
		}

		return true;
	}
}
