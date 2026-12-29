using Cvolo.Observability.Abstractions;

namespace Cvolo.Observability;

/// <summary>
/// Runtime configuration for the observer/writer (default limits: 32 MiB per file,
/// 256 MiB total, and a 180 s repro duration). All limits are enforced by the writer;
/// producers never block.
/// </summary>
public sealed class ObservabilityOptions
{
	/// <summary>
	/// Default maximum size of one JSONL file in bytes before rotation.
	/// </summary>
	public const long DefaultMaxFileSizeBytes = 32L * 1024 * 1024;

	/// <summary>
	/// Default maximum retained size across all rotated files in bytes.
	/// </summary>
	public const long DefaultMaxTotalSizeBytes = 256L * 1024 * 1024;

	/// <summary>
	/// Initial recording mode. <see cref="ObservabilityMode.Off"/> performs no work at all.
	/// </summary>
	public ObservabilityMode Mode { get; set; } = ObservabilityMode.Off;

	/// <summary>
	/// Emitter name written into the envelope.
	/// </summary>
	public string Emitter { get; set; } = "tooling";

	/// <summary>
	/// Bounded queue capacity in events. A full queue drops verbose-first and counts every loss.
	/// </summary>
	public int QueueCapacity { get; set; } = 16_384;

	/// <summary>
	/// Maximum events written per drain batch.
	/// </summary>
	public int WriteBatchSize { get; set; } = 256;

	/// <summary>
	/// Background drain interval for batch writes.
	/// </summary>
	public TimeSpan FlushInterval { get; set; } = TimeSpan.FromMilliseconds(200);

	/// <summary>
	/// Best-effort deadline for flushing remaining events on shutdown. Never a durability promise.
	/// </summary>
	public TimeSpan ShutdownFlushDeadline { get; set; } = TimeSpan.FromSeconds(2);

	/// <summary>
	/// Per-file rotation size.
	/// </summary>
	public long MaxFileSizeBytes { get; set; } = DefaultMaxFileSizeBytes;

	/// <summary>
	/// Total retained size across rotated files.
	/// </summary>
	public long MaxTotalSizeBytes { get; set; } = DefaultMaxTotalSizeBytes;

	/// <summary>
	/// Maximum rotated files kept per stream for retention.
	/// </summary>
	public int MaxRotatedFiles { get; set; } = 16;

	/// <summary>
	/// JSONL output file; null selects in-memory collector-only mode.
	/// </summary>
	public string? OutputPath { get; set; }

	/// <summary>
	/// Optional session id supplied by the client; shared session ids are passed client to server.
	/// </summary>
	public string? SessionId { get; set; }

	/// <summary>
	/// Optional server instance id supplied by the host process.
	/// </summary>
	public string? ServerInstanceId { get; set; }

	/// <summary>
	/// Maps the mode to the maximum recorded detail level:
	/// basic→L0, detailed→L0+L1, repro→L0+L1+L2. Independent of source consent.
	/// </summary>
	public static DiagnosticDetail MaxDetailFor(ObservabilityMode mode)
	{
		return mode switch
		{
			ObservabilityMode.Basic => DiagnosticDetail.L0,
			ObservabilityMode.Detailed => DiagnosticDetail.L1,
			ObservabilityMode.Repro => DiagnosticDetail.L2,
			_ => DiagnosticDetail.L0,
		};
	}
}
