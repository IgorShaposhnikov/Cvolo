using System.Diagnostics;

namespace Cvolo.Observability;

/// <summary>
/// Real process clock backed by <see cref="Stopwatch.GetTimestamp"/> for monotonic
/// measurements and <see cref="DateTime.UtcNow"/> for wall time.
/// </summary>
/// <param name="clockId">
/// Explicit clock domain identifier; when omitted, a unique identifier is generated.
/// </param>
public sealed class SystemObservabilityClock(string? clockId = null) : IObservabilityClock
{
	/// <summary>
	/// Stable identifier for this clock domain, generated when no explicit id is supplied.
	/// </summary>
	public string ClockId { get; } = clockId ?? $"clock-{Guid.NewGuid():N}";

	/// <summary>
	/// Monotonic ticks per second reported by <see cref="Stopwatch.Frequency"/>.
	/// </summary>
	public long Frequency
	{
		get => Stopwatch.Frequency;
	}

	/// <summary>
	/// Current monotonic timestamp from <see cref="Stopwatch.GetTimestamp"/>.
	/// </summary>
	public long Timestamp
	{
		get => Stopwatch.GetTimestamp();
	}

	/// <summary>
	/// Current UTC time converted to ticks for readable event timestamps.
	/// </summary>
	public long UtcNowTicks
	{
		get => DateTime.UtcNow.Ticks;
	}
}
