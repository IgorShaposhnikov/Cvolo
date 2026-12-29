namespace Cvolo.Observability;

/// <summary>
/// Identity and lifecycle ids of one emitter process:
/// <c>sessionId</c> = logical client session (may be passed in from the client),
/// <c>serverInstanceId</c> = fresh id per server process launch (never a PID),
/// <c>emitterInstanceId</c> = per process/worker writer run,
/// <c>recordingEpoch</c> = bumps on every effective policy transition.
/// </summary>
public sealed class ObservabilityIdentity
{
	private long _recordingEpoch;

	/// <summary>
	/// Creates the identity for one emitter process, generating missing session, server,
	/// and emitter-instance ids and storing the initial recording epoch.
	/// </summary>
	/// <param name="emitter">
	/// Source component name; must contain a non-whitespace value.
	/// </param>
	public ObservabilityIdentity(
		string emitter,
		string? sessionId = null,
		string? serverInstanceId = null,
		string? emitterInstanceId = null,
		long recordingEpoch = 0)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(emitter);
		Emitter = emitter;
		SessionId = sessionId ?? Guid.NewGuid().ToString("N");
		ServerInstanceId = serverInstanceId ?? Guid.NewGuid().ToString("N");
		EmitterInstanceId = emitterInstanceId ?? Guid.NewGuid().ToString("N");
		_recordingEpoch = recordingEpoch;
	}

	/// <summary>
	/// Source component name: "tooling", "lsp", "compiler", "cli", or "test".
	/// </summary>
	public string Emitter { get; }

	/// <summary>
	/// Logical client session identifier, generated when none was supplied.
	/// </summary>
	public string SessionId { get; }

	/// <summary>
	/// Identifier for this server process launch, generated when none was supplied.
	/// </summary>
	public string ServerInstanceId { get; }

	/// <summary>
	/// Identifier for this emitter or writer run, generated when none was supplied.
	/// </summary>
	public string EmitterInstanceId { get; }

	/// <summary>
	/// Current recording epoch, advanced by effective policy transitions.
	/// </summary>
	public long RecordingEpoch
	{
		get => Interlocked.Read(ref _recordingEpoch);
	}

	/// <summary>
	/// Atomically moves to a new recording epoch. Returns the previous epoch so the
	/// caller can record the transition (recording.mode_changed / recording.cutoff).
	/// </summary>
	public long TransitionRecordingEpoch(long newEpoch)
	{
		long previous;

		do
		{
			previous = Interlocked.Read(ref _recordingEpoch);

			if (newEpoch <= previous)
				return previous;
		}
		while (Interlocked.CompareExchange(ref _recordingEpoch, newEpoch, previous) != previous);

		return previous;
	}
}
