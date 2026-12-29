using Cvolo.Observability.Abstractions;

namespace Cvolo.Observability;

/// <summary>
/// Immutable loss record for one priority lane: every dropped event is counted,
/// with the producer-sequence range of the loss so analyzers can mark a loss region
/// instead of silently losing continuity.
/// </summary>
/// <param name="DroppedCount">
/// Number of events dropped from the lane.
/// </param>
/// <param name="FirstDroppedSequence">
/// Producer sequence of the first event dropped from the lane.
/// </param>
/// <param name="LastDroppedSequence">
/// Producer sequence of the most recently dropped event from the lane.
/// </param>
public readonly record struct QueueLossRegion(long DroppedCount, long FirstDroppedSequence, long LastDroppedSequence);

/// <summary>
/// Point-in-time queue statistics.
/// </summary>
/// <param name="Enqueued">
/// Total events accepted into the queue since creation.
/// </param>
/// <param name="DroppedP0">
/// Number of critical-priority events dropped.
/// </param>
/// <param name="DroppedP1">
/// Number of high-priority events dropped.
/// </param>
/// <param name="DroppedP2">
/// Number of verbose-priority events dropped.
/// </param>
/// <param name="LossP0">
/// Loss range for critical-priority drops, when any occurred.
/// </param>
/// <param name="LossP1">
/// Loss range for high-priority drops, when any occurred.
/// </param>
/// <param name="LossP2">
/// Loss range for verbose-priority drops, when any occurred.
/// </param>
public sealed record QueueStatistics(
	long Enqueued,
	long DroppedP0,
	long DroppedP1,
	long DroppedP2,
	QueueLossRegion? LossP0,
	QueueLossRegion? LossP1,
	QueueLossRegion? LossP2)
{
	/// <summary>
	/// Total dropped events across all three priority lanes.
	/// </summary>
	public long DroppedTotal => DroppedP0 + DroppedP1 + DroppedP2;

	/// <summary>
	/// True when any event was dropped — replay cannot claim completeness.
	/// </summary>
	public bool HasLoss => DroppedTotal > 0;
}

/// <summary>
/// Bounded multi-producer queue with three priority lanes.
/// Producers never block: on overflow, verbose (P2) is dropped first, then P1; P0 is
/// only displaced by another P0's admission when no P1/P2 remains. Every drop is counted
/// with its producer-sequence range — never silent. The internal lock is held only for
/// O(1) queue operations with no serialization, ToString, or callbacks under the lock.
/// </summary>
public sealed class BoundedEventQueue
{
	/// <summary>
	/// Gate protecting all priority lanes and loss counters.
	/// </summary>
	private readonly Lock _gate = new();

	/// <summary>
	/// Maximum number of queued events shared across all priority lanes.
	/// </summary>
	private readonly int _capacity;

	/// <summary>
	/// Critical-priority lane that is drained first.
	/// </summary>
	private Queue<StampedEvent> _p0 = new();

	/// <summary>
	/// High-priority lane drained after the critical lane.
	/// </summary>
	private Queue<StampedEvent> _p1 = new();

	/// <summary>
	/// Verbose-priority lane dropped first when the queue overflows.
	/// </summary>
	private Queue<StampedEvent> _p2 = new();

	/// <summary>
	/// Total events accepted into the queue since creation.
	/// </summary>
	private long _enqueued;

	/// <summary>
	/// Number of critical-priority events dropped.
	/// </summary>
	private long _droppedP0;

	/// <summary>
	/// Number of high-priority events dropped.
	/// </summary>
	private long _droppedP1;

	/// <summary>
	/// Number of verbose-priority events dropped.
	/// </summary>
	private long _droppedP2;

	/// <summary>
	/// Producer sequence of the first dropped critical-priority event, when any.
	/// </summary>
	private long? _firstDroppedP0;

	/// <summary>
	/// Producer sequence of the most recently dropped critical-priority event.
	/// </summary>
	private long _lastDroppedP0;

	/// <summary>
	/// Producer sequence of the first dropped high-priority event, when any.
	/// </summary>
	private long? _firstDroppedP1;

	/// <summary>
	/// Producer sequence of the most recently dropped high-priority event.
	/// </summary>
	private long _lastDroppedP1;

	/// <summary>
	/// Producer sequence of the first dropped verbose-priority event, when any.
	/// </summary>
	private long? _firstDroppedP2;

	/// <summary>
	/// Producer sequence of the most recently dropped verbose-priority event.
	/// </summary>
	private long _lastDroppedP2;

	/// <summary>
	/// Creates a bounded queue whose capacity is shared across all three priority lanes.
	/// </summary>
	/// <param name="capacity">
	/// Maximum number of queued events; must be at least one.
	/// </param>
	public BoundedEventQueue(int capacity)
	{
		ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
		_capacity = capacity;
	}

	/// <summary>
	/// Maximum number of queued events shared across all priority lanes.
	/// </summary>
	public int Capacity
	{
		get => _capacity;
	}

	/// <summary>
	/// Current number of queued events across all three priority lanes.
	/// </summary>
	public int Count
	{
		get
		{
			lock (_gate)
			{
				return _p0.Count + _p1.Count + _p2.Count;
			}
		}
	}

	/// <summary>
	/// Non-blocking accept. Returns false when an event was dropped; drops are always
	/// counted in <see cref="GetStatistics"/> with sequence ranges.
	/// </summary>
	public bool TryEnqueue(in StampedEvent evt)
	{
		lock (_gate)
		{
			if (_p0.Count + _p1.Count + _p2.Count >= _capacity)
			{
				// Drop verbose first: oldest P2, then oldest P1.
				if (_p2.Count > 0)
				{
					RecordDrop(_p2.Dequeue());
				}
				else if (_p1.Count > 0)
				{
					RecordDrop(_p1.Dequeue());
				}
				else
				{
					// Everything queued is P0: drop the incoming event (P0 included) —
					// the queue must stay bounded.
					RecordDrop(evt);

					return false;
				}
			}

			switch (evt.Event.Priority)
			{
				case EventPriority.P0:
					_p0.Enqueue(evt);

					break;
				case EventPriority.P1:
					_p1.Enqueue(evt);

					break;
				default:
					_p2.Enqueue(evt);

					break;
			}

			_enqueued++;

			return true;
		}
	}

	/// <summary>
	/// Removes up to <paramref name="max"/> events, highest priority first, preserving FIFO
	/// within each lane.
	/// </summary>
	public int Drain(int max, List<StampedEvent> into)
	{
		ArgumentOutOfRangeException.ThrowIfLessThan(max, 1);
		ArgumentNullException.ThrowIfNull(into);

		lock (_gate)
		{
			var taken = 0;
			taken += DrainLane(ref _p0, max - taken, into);
			taken += DrainLane(ref _p1, max - taken, into);
			taken += DrainLane(ref _p2, max - taken, into);

			return taken;
		}
	}

	/// <summary>
	/// Empties the queue into <paramref name="into"/> in priority order for a shutdown
	/// flush.
	/// </summary>
	public int DrainAll(List<StampedEvent> into)
	{
		ArgumentNullException.ThrowIfNull(into);

		lock (_gate)
		{
			return DrainLane(ref _p0, int.MaxValue, into)
				+ DrainLane(ref _p1, int.MaxValue, into)
				+ DrainLane(ref _p2, int.MaxValue, into);
		}
	}

	/// <summary>
	/// True when at least one event has been dropped from any priority lane without
	/// allocating a full statistics snapshot.
	/// </summary>
	internal bool HasRecordedLoss
	{
		get
		{
			lock (_gate)
			{
				return _droppedP0 + _droppedP1 + _droppedP2 > 0;
			}
		}
	}

	/// <summary>
	/// Creates a consistent snapshot of accepted, dropped, and loss-region counters
	/// under the queue gate.
	/// </summary>
	public QueueStatistics GetStatistics()
	{
		lock (_gate)
		{
			return new QueueStatistics(
				_enqueued,
				_droppedP0,
				_droppedP1,
				_droppedP2,
				MakeLoss(_droppedP0, _firstDroppedP0, _lastDroppedP0),
				MakeLoss(_droppedP1, _firstDroppedP1, _lastDroppedP1),
				MakeLoss(_droppedP2, _firstDroppedP2, _lastDroppedP2));
		}
	}

	/// <summary>
	/// Builds a loss-region snapshot for a lane only when at least one drop was recorded;
	/// untouched lanes report no loss region.
	/// </summary>
	private static QueueLossRegion? MakeLoss(long count, long? first, long last)
	{
		return count > 0 && first is long f ? new QueueLossRegion(count, f, last) : null;
	}

	/// <summary>
	/// Moves up to <paramref name="max"/> events from one priority lane into the target
	/// list while preserving FIFO order; the caller must hold the queue gate.
	/// </summary>
	private static int DrainLane(ref Queue<StampedEvent> lane, int max, List<StampedEvent> into)
	{
		var taken = 0;

		while (taken < max && lane.Count > 0)
		{
			into.Add(lane.Dequeue());
			taken++;
		}

		return taken;
	}

	/// <summary>
	/// Counts one dropped event under its own priority and records the producer-sequence
	/// loss range.
	/// </summary>
	private void RecordDrop(in StampedEvent dropped)
	{
		var sequence = dropped.ProducerSequence;

		switch (dropped.Event.Priority)
		{
			case EventPriority.P0:
				_droppedP0++;
				_firstDroppedP0 ??= sequence;
				_lastDroppedP0 = sequence;

				break;
			case EventPriority.P1:
				_droppedP1++;
				_firstDroppedP1 ??= sequence;
				_lastDroppedP1 = sequence;

				break;
			default:
				_droppedP2++;
				_firstDroppedP2 ??= sequence;
				_lastDroppedP2 = sequence;

				break;
		}
	}
}
