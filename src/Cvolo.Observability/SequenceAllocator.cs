namespace Cvolo.Observability;

/// <summary>
/// Atomic per-emitter producer sequence: assigned at event acceptance, before any
/// queueing. File order may differ from producer order across emitters; readers sort
/// per emitter instead of assuming global ordering.
/// </summary>
public sealed class SequenceAllocator(long firstSequence = 1)
{
	/// <summary>
	/// Last sequence number handed out; starts one below the first assigned value.
	/// </summary>
	private long _current = firstSequence - 1;

	/// <summary>
	/// Returns the next strictly increasing sequence number (starts at <paramref name="firstSequence"/>).
	/// </summary>
	public long Next()
	{
		return Interlocked.Increment(ref _current);
	}

	/// <summary>
	/// Highest sequence handed out so far (0 when none).
	/// </summary>
	public long Current
	{
		get => Interlocked.Read(ref _current);
	}
}
