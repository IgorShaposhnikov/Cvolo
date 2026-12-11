using System.Diagnostics.CodeAnalysis;

namespace Cvolo.Analysis.Dataflow;

/// <summary>
/// Shared finite-domain propagation over reachable analysis positions.
/// A missing position is unreachable; the domain supplies the join and
/// must return the previous immutable state when the join is unchanged.
/// A null join is a rejected invariant, never a successful fixed point.
/// Positions can include cleanup invocation context as well as CFG blocks.
/// </summary>
internal sealed class FlowWorklist<TPoint, TState>(Func<TState, TState, TState?> join)
	where TPoint : notnull
	where TState : class
{
	private readonly Dictionary<TPoint, TState> _states = new();
	private readonly Queue<TPoint> _pending = new();
	private readonly HashSet<TPoint> _scheduled = new();

	internal IReadOnlyDictionary<TPoint, TState> States => _states;

	/// <summary>
	/// Adds a reachable incoming fact. An already scheduled position
	/// observes the most recent joined state when it is dequeued.
	/// </summary>
	internal bool TryPropagate(TPoint point, TState incoming)
	{
		if (_states.TryGetValue(point, out var previous))
		{
			var merged = join(previous, incoming);
			if (merged is null)
				return false;

			if (ReferenceEquals(previous, merged))
				return true;

			_states[point] = merged;
		}
		else
		{
			_states.Add(point, incoming);
		}

		if (_scheduled.Add(point))
			_pending.Enqueue(point);

		return true;
	}

	internal bool TryDequeue([MaybeNullWhen(false)] out TPoint point)
	{
		if (!_pending.TryDequeue(out point))
			return false;

		_scheduled.Remove(point);
		return true;
	}
}
