using Cvolo.Observability.Abstractions;

namespace Cvolo.Observability;

/// <summary>
/// Immutable accepted event: payload plus emit-time stamps (producerSequence,
/// timestamps from the emitter's own clock domain, recording epoch in force at emit).
/// </summary>
/// <param name="evt">
/// Compiler event payload accepted into the queue.
/// </param>
/// <param name="producerSequence">
/// Producer-local sequence assigned when the event was accepted.
/// </param>
/// <param name="timestampUtcTicks">
/// Wall-clock UTC timestamp in ticks captured at acceptance.
/// </param>
/// <param name="monotonicTicks">
/// Monotonic clock ticks captured at acceptance.
/// </param>
/// <param name="recordingEpoch">
/// Recording epoch in force when the event was accepted.
/// </param>
public readonly struct StampedEvent(in CompilerEvent evt, long producerSequence, long timestampUtcTicks, long monotonicTicks, long recordingEpoch)
{
	/// <summary>
	/// Original compiler event payload accepted into the queue.
	/// </summary>
	public CompilerEvent Event { get; } = evt;

	/// <summary>
	/// Producer-local sequence assigned when the event was accepted.
	/// </summary>
	public long ProducerSequence { get; } = producerSequence;

	/// <summary>
	/// Wall-clock UTC timestamp in ticks captured at acceptance.
	/// </summary>
	public long TimestampUtcTicks { get; } = timestampUtcTicks;

	/// <summary>
	/// Monotonic clock ticks captured at acceptance.
	/// </summary>
	public long MonotonicTicks { get; } = monotonicTicks;

	/// <summary>
	/// Recording epoch in force when the event was accepted.
	/// </summary>
	public long RecordingEpoch { get; } = recordingEpoch;
}
