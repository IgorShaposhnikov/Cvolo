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
	// Domain join supplied by the caller; a null result rejects the invariant.
	private readonly Func<TState, TState, TState?> _join;
	// Optional resource limits governing propagation and dequeue work.
	private readonly FlowTerminationPolicy? _policy;
	// Cancellation signal checked before every propagation and dequeue step.
	private readonly CancellationToken _cancellationToken;
	// Accepted states indexed by reachable analysis position.
	private readonly Dictionary<TPoint, TState> _states = new();
	// Positions waiting to be propagated.
	private readonly Queue<TPoint> _pending = new();
	// Positions currently present in the pending queue, used to coalesce scheduling.
	private readonly HashSet<TPoint> _scheduled = new();
	// Number of propagated states consumed from the worklist.
	private int _steps;
	// Terminal failure recorded for the current solve, if any.
	private FlowSolveFailure? _failure;
	// Whether the most recent join was rejected by the domain.
	private bool _joinRejected;

	/// <summary>
	/// Creates a finite worklist using the supplied domain join and optional
	/// resource limits. Exhaustion is reported explicitly through
	/// <see cref="Failure"/> and never becomes a converged state.
	/// </summary>
	internal FlowWorklist(
		Func<TState, TState, TState?> join,
		FlowTerminationPolicy? policy = null,
		CancellationToken cancellationToken = default)
	{
		_join = join;
		_policy = policy;
		_cancellationToken = cancellationToken;
	}

	/// <summary>
	/// Accepted states currently available for inspection, indexed by reachable analysis
	/// position.
	/// </summary>
	internal IReadOnlyDictionary<TPoint, TState> States
	{
		get => _states;
	}

	/// <summary>
	/// Explicit failure observed by this worklist, or null while usable.
	/// </summary>
	internal FlowSolveFailure? Failure
	{
		get => _failure;
	}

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
	internal bool JoinRejected
	{
		get => _joinRejected;
	}

	/// <summary>
	/// Adds a reachable incoming fact. An already scheduled position
	/// observes the most recent joined state when it is dequeued.
	/// </summary>
	internal bool TryPropagate(TPoint point, TState incoming)
	{
		if (!TryContinue(out _))
			return false;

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
				return true;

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

	/// <summary>
	/// Removes the next scheduled position after checking cancellation and
	/// failure state. Returns false when the worklist is empty or unusable.
	/// </summary>
	/// <param name="point">
	/// Receives the dequeued position, or the default value when no position
	/// is available.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when a position was dequeued; otherwise
	/// <see langword="false"/>.
	/// </returns>
	internal bool TryDequeue([MaybeNullWhen(false)] out TPoint point)
	{
		point = default;

		if (_failure is not null)
			return false;

		if (!_pending.TryDequeue(out point))
			return false;

		if (!TryContinue(out _))
		{
			point = default;

			return false;
		}

		_steps++;
		_scheduled.Remove(point);

		return true;
	}

	/// <summary>
	/// Checks cancellation and resource limits before a queue operation,
	/// recording the first terminal failure so it can be reported through
	/// <see cref="Failure"/>.
	/// </summary>
	/// <param name="failure">
	/// Receives the active or newly recorded failure, or <see langword="null"/>
	/// when the worklist can continue.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the worklist can continue; otherwise
	/// <see langword="false"/>.
	/// </returns>
	private bool TryContinue(out FlowSolveFailure? failure)
	{
		failure = _failure;

		if (_failure is not null)
			return false;

		if (_cancellationToken.IsCancellationRequested)
		{
			var message = "The dataflow worklist was cancelled before convergence.";
			_failure = new FlowSolveFailure(FlowSolveStatus.Cancelled, message);
			failure = _failure;

			return false;
		}

		if (_policy?.MaxSteps is { } limit && _steps >= limit)
		{
			var message = $"The dataflow worklist exceeded its resource budget of {limit} steps.";
			_failure = new FlowSolveFailure(FlowSolveStatus.BudgetExceeded, message);
			failure = _failure;

			return false;
		}

		if (_policy?.MaxIterations is { } iterations && _steps >= iterations)
		{
			var message = $"The dataflow worklist exceeded its iteration budget of {iterations}.";
			_failure = new FlowSolveFailure(FlowSolveStatus.BudgetExceeded, message);
			failure = _failure;

			return false;
		}

		return true;
	}
}
