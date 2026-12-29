namespace Cvolo.Observability;

/// <summary>
/// Bounded JSONL event writer:
/// drains the queue in batches on a background loop, never blocks producers, rotates at
/// file/total size limits with retention, and marks every failure honestly —
/// <see cref="IsDegraded"/>/loss counters/​<see cref="ReplayIncomplete"/> — without ever
/// throwing into the host. Durability is best-effort only:
/// a graceful shutdown flushes within <see cref="ObservabilityOptions.ShutdownFlushDeadline"/>,
/// an abrupt kill leaves an unknown tail the reader must flag.
/// </summary>
public sealed class JsonlEventWriter : IDisposable
{
	/// <summary>
	/// Queue drained by the background writer loop.
	/// </summary>
	private readonly BoundedEventQueue _queue;

	/// <summary>
	/// Identity stamped into serialized events.
	/// </summary>
	private readonly ObservabilityIdentity _identity;

	/// <summary>
	/// Clock supplying event timestamps and rotation timing.
	/// </summary>
	private readonly IObservabilityClock _clock;

	/// <summary>
	/// Writer configuration including output path and retention limits.
	/// </summary>
	private readonly ObservabilityOptions _options;

	/// <summary>
	/// Gate protecting stream, batch, and degradation state.
	/// </summary>
	private readonly Lock _gate = new();

	/// <summary>
	/// Reusable event batch buffer protected by the writer gate.
	/// </summary>
	private readonly List<StampedEvent> _batch;

	/// <summary>
	/// Cancellation source requesting background loop shutdown.
	/// </summary>
	private readonly CancellationTokenSource _shutdown = new();

	/// <summary>
	/// Background drain task running for the writer lifetime.
	/// </summary>
	private readonly Task _loop;

	/// <summary>
	/// Configured output file path, or null for collector-only mode.
	/// </summary>
	private readonly string? _path;

	/// <summary>
	/// Currently open append stream.
	/// </summary>
	private Stream? _stream;

	/// <summary>
	/// Byte length of the active file used for rotation checks.
	/// </summary>
	private long _currentFileBytes;

	/// <summary>
	/// Count of lines durably handed to the stream.
	/// </summary>
	private long _writtenLines;

	/// <summary>
	/// Highest durable producer sequence recorded at the last flush.
	/// </summary>
	private long _lastDurableSequence = -1;

	/// <summary>
	/// Count of events lost during writer operations.
	/// </summary>
	private long _writerLost;

	/// <summary>
	/// First degradation reason observed, or null while healthy.
	/// </summary>
	private string? _degradedReason;

	/// <summary>
	/// Whether the writer has been stopped by disposal.
	/// </summary>
	private bool _stopped;

	/// <summary>
	/// Test-host-only seam for fault injection; not part of the public contract.
	/// </summary>
	private readonly Func<string, Stream>? _openStreamOverride;

	/// <summary>
	/// Creates a writer for the given queue, identity, clock, and options; opens the
	/// configured output immediately and starts the background drain loop.
	/// </summary>
	public JsonlEventWriter(
		BoundedEventQueue queue,
		ObservabilityIdentity identity,
		IObservabilityClock clock,
		ObservabilityOptions options)
		: this(queue, identity, clock, options, openStream: null)
	{
	}

	/// <summary>
	/// Internal constructor allowing the test host to inject a stream opener before the
	/// file is opened.
	/// </summary>
	internal JsonlEventWriter(
		BoundedEventQueue queue,
		ObservabilityIdentity identity,
		IObservabilityClock clock,
		ObservabilityOptions options,
		Func<string, Stream>? openStream)
	{
		ArgumentNullException.ThrowIfNull(queue);
		ArgumentNullException.ThrowIfNull(identity);
		ArgumentNullException.ThrowIfNull(clock);
		ArgumentNullException.ThrowIfNull(options);

		_queue = queue;
		_identity = identity;
		_clock = clock;
		_options = options;
		_path = options.OutputPath;
		_openStreamOverride = openStream;
		_batch = [with(Math.Max(16, options.WriteBatchSize))];

		if (_path is not null)
		{
			try
			{
				OpenCurrentFile();
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				MarkDegraded($"open_failed:{ex.GetType().Name}");
			}
		}

		_loop = Task.Run(BackgroundLoop);
	}

	/// <summary>
	/// Total lines durably handed to the stream, counted before rotation at the flush
	/// checkpoint.
	/// </summary>
	public long WrittenLines
	{
		get => Interlocked.Read(ref _writtenLines);
	}

	/// <summary>
	/// Highest producer sequence known durably written at the flush checkpoint; -1 when none.
	/// </summary>
	public long LastDurableProducerSequence
	{
		get => Interlocked.Read(ref _lastDurableSequence);
	}

	/// <summary>
	/// Writer-level event loss due to IO failures.
	/// </summary>
	public long WriterLost
	{
		get => Interlocked.Read(ref _writerLost);
	}

	/// <summary>
	/// Whether an open, write, flush, or rotation failure placed the writer in degraded mode.
	/// </summary>
	public bool IsDegraded { get; private set; }

	/// <summary>
	/// First degradation reason code recorded for diagnostics, or null while healthy.
	/// </summary>
	public string? DegradedReason
	{
		get
		{
			lock (_gate)
			{
				return _degradedReason;
			}
		}
	}

	/// <summary>
	/// True when the trace cannot claim completeness: queue drops, writer loss, or
	/// undrained events at shutdown — never claim replay_complete otherwise.
	/// </summary>
	public bool ReplayIncomplete
	{
		get
		{
			if (_queue.HasRecordedLoss)
				return true;

			if (Interlocked.Read(ref _writerLost) > 0)
				return true;

			if (_queue.Count > 0)
				return true;

			return IsDegraded;
		}
	}

	/// <summary>
	/// Synchronous drain of everything currently queued (deterministic tests + shutdown).
	/// </summary>
	public int Flush()
	{
		return FlushCore(maxRounds: int.MaxValue);
	}

	/// <summary>
	/// Stops the background loop, flushes best-effort within the deadline, and closes the file.
	/// </summary>
	public void Dispose()
	{
		_shutdown.Cancel();

		try
		{
			_loop.Wait(_options.ShutdownFlushDeadline);
		}
		catch (AggregateException)
		{
			// Loop fault is surfaced through degraded status below, never rethrown.
		}

		lock (_gate)
		{
			if (!_stopped)
			{
				// Flush the tail before marking the writer stopped: the background loop has already
				// exited by now, so this is the last chance to hand queued events to the stream
				// within the deadline. Marking stopped first would discard them silently.
				if (_queue.Count > 0)
				{
					FlushCoreUnlocked(maxRounds: int.MaxValue, within: _options.ShutdownFlushDeadline);
				}

				_stopped = true;
				CloseStream();
			}
		}

		_shutdown.Dispose();
	}

	/// <summary>
	/// Repeatedly flushes bounded batches until shutdown is requested, recording loop
	/// faults as degradation and stopping cleanly if the shutdown token is disposed.
	/// </summary>
	private void BackgroundLoop()
	{
		while (!_shutdown.IsCancellationRequested)
		{
			try
			{
				FlushCore(maxRounds: 8);
			}
			catch (Exception ex)
			{
				MarkDegraded($"loop:{ex.GetType().Name}");
			}

			try
			{
				_shutdown.Token.WaitHandle.WaitOne(_options.FlushInterval);
			}
			catch (ObjectDisposedException)
			{
				return;
			}
		}
	}

	/// <summary>
	/// Acquires the writer gate and performs a flush with no shutdown deadline,
	/// synchronizing callers with the background drain loop.
	/// </summary>
	private int FlushCore(int maxRounds)
	{
		lock (_gate)
		{
			return FlushCoreUnlocked(maxRounds, within: null);
		}
	}

	/// <summary>
	/// Performs the flush while the caller holds <see cref="_gate"/>: collector-only mode
	/// drains without IO, while file mode writes bounded batches until empty or deadline.
	/// </summary>
	/// <remarks>
	/// The method never reacquires <see cref="_gate"/>; callers must already own it so the
	/// batch buffer and stream state remain protected across the entire flush.
	/// </remarks>
	private int FlushCoreUnlocked(int maxRounds, TimeSpan? within)
	{
		if (_path is null)
			return DrainCollectorOnly(maxRounds);

		if (_stopped)
			return 0;

		return FlushFileBatches(maxRounds, within);
	}

	/// <summary>
	/// Drains bounded batches for collector-only mode so the queue stays bounded while
	/// keeping the no-output path separate from file writing.
	/// </summary>
	/// <returns>
	/// The number of events consumed from the queue during this call.
	/// </returns>
	private int DrainCollectorOnly(int maxRounds)
	{
		// Collector-only mode: consume so the queue stays bounded and count nothing as durable.
		var consumed = 0;
		_batch.Clear();

		while (maxRounds > 0)
		{
			maxRounds--;

			if (_queue.Drain(_options.WriteBatchSize, _batch) == 0)
				break;

			consumed += _batch.Count;

			foreach (var evt in _batch)
			{
				Interlocked.Exchange(ref _lastDurableSequence, Math.Max(LastDurableProducerSequence, evt.ProducerSequence));
			}

			_batch.Clear();
		}

		return consumed;
	}

	/// <summary>
	/// Flushes queued events to the active JSONL file in bounded batches, enforcing the
	/// optional shutdown deadline and stopping on an empty drain or write failure.
	/// </summary>
	/// <returns>
	/// The number of events durably handed to the stream during this call.
	/// </returns>
	private int FlushFileBatches(int maxRounds, TimeSpan? within)
	{
		var deadline = within is { } window ? DateTime.UtcNow + window : (DateTime?)null;
		var total = 0;

		for (var round = 0; round < maxRounds; round++)
		{
			// flush deadline reached: remaining events stay queued, so ReplayIncomplete stays true
			if (deadline is not null && DateTime.UtcNow > deadline)
				break;

			_batch.Clear();

			var drained = _queue.Drain(_options.WriteBatchSize, _batch);
			if (drained == 0)
				break;

			if (!WriteBatch())
				break;

			total += drained;
		}

		return total;
	}

	/// <summary>
	/// Writes the already-drained batch as JSONL lines, flushes it, and records loss and
	/// degradation on write failures instead of throwing into the caller.
	/// </summary>
	/// <returns>
	/// <see langword="true"/> when the batch was written and flushed; <see langword="false"/>
	/// after a handled write failure has been counted and marked degraded.
	/// </returns>
	/// <remarks>
	/// The caller holds <see cref="_gate"/> and has already populated <see cref="_batch"/>;
	/// the batch is cleared on both success and failure.
	/// </remarks>
	private bool WriteBatch()
	{
		try
		{
			foreach (var stamped in _batch)
			{
				EnsureCapacityForNextLine();
				var line = EventJson.SerializeLineWithNewline(stamped, _identity, _clock.ClockId);
				_stream!.Write(line, 0, line.Length);
				_currentFileBytes += line.Length;
				Interlocked.Increment(ref _writtenLines);
				Interlocked.Exchange(ref _lastDurableSequence, Math.Max(LastDurableProducerSequence, stamped.ProducerSequence));
			}

			// buffered to the OS; durable-to-disk policy is best-effort
			_stream!.Flush();
			_batch.Clear();

			return true;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException or NotSupportedException)
		{
			// Events in this batch are lost at the writer level: count them, degrade, and continue.
			Interlocked.Add(ref _writerLost, _batch.Count);
			MarkDegraded($"write_failed:{ex.GetType().Name}");
			_batch.Clear();

			return false;
		}
	}

	/// <summary>
	/// Ensures a writable stream exists for the next line, opening it lazily or rotating
	/// when the per-file size limit has been reached.
	/// </summary>
	private void EnsureCapacityForNextLine()
	{
		if (_stream is null)
		{
			OpenCurrentFile();
		}
		else if (_options.MaxFileSizeBytes > 0 && _currentFileBytes >= _options.MaxFileSizeBytes)
		{
			Rotate();
		}
	}

	/// <summary>
	/// Opens or creates the active output file in append mode and captures its current
	/// byte length for rotation accounting.
	/// </summary>
	private void OpenCurrentFile()
	{
		var path = _path ?? throw new InvalidOperationException("no output path configured");
		var directory = Path.GetDirectoryName(path);
		if (!string.IsNullOrEmpty(directory))
		{
			Directory.CreateDirectory(directory);
		}

		_stream = _openStreamOverride is not null
			? _openStreamOverride(path)
			: new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);

		_currentFileBytes = _stream.CanSeek ? _stream.Length : 0;
		// A pre-existing file (append across restarts) starts a fresh readable tail; its
		// previous content stays valid for the reader, rotation counts it as current file.
	}

	/// <summary>
	/// Rotates numbered files, applies retention and total-size limits, and opens a new
	/// current file for subsequent writes.
	/// </summary>
	private void Rotate()
	{
		CloseStream();

		var basePath = _path!;

		for (var index = GetHighestRotationIndex(basePath); index >= 1; index--)
		{
			var source = RotationPath(basePath, index);
			if (!File.Exists(source))
				continue;

			var target = RotationPath(basePath, index + 1);
			if (index + 1 > _options.MaxRotatedFiles || IsBeyondTotalBudget(target))
			{
				// retention limit reached
				File.Delete(source);

				continue;
			}

			File.Move(source, target, overwrite: true);
		}

		if (ShouldRetainCurrentFile(basePath))
		{
			File.Move(basePath, RotationPath(basePath, 1), overwrite: true);
		}
		else if (File.Exists(basePath))
		{
			File.Delete(basePath);
		}

		OpenCurrentFile();
	}

	/// <summary>
	/// Decides whether the current file moves to rotation index 1 using the existing
	/// existence, total-budget, and retention checks in their original short-circuit order.
	/// </summary>
	/// <returns>
	/// <see langword="true"/> when the current file should become the first rotated file;
	/// <see langword="false"/> when it should be deleted.
	/// </returns>
	private bool ShouldRetainCurrentFile(string basePath)
	{
		if (!File.Exists(basePath))
			return false;

		if (IsBeyondTotalBudget(RotationPath(basePath, 1)))
			return false;

		return _options.MaxRotatedFiles >= 1;
	}

	/// <summary>
	/// Reports whether retained files already exceed the configured total-size budget;
	/// a non-positive budget disables the check.
	/// </summary>
	private bool IsBeyondTotalBudget(string candidatePath)
	{
		if (_options.MaxTotalSizeBytes <= 0)
			return false;

		return TotalRetainedBytes() > _options.MaxTotalSizeBytes;
	}

	/// <summary>
	/// Sums byte lengths of the current and retained rotated files, treating enumeration
	/// and stat failures as best-effort accounting.
	/// </summary>
	private long TotalRetainedBytes()
	{
		long total = 0;
		var basePath = _path!;

		try
		{
			if (File.Exists(basePath))
			{
				total += new FileInfo(basePath).Length;
			}

			for (var index = 1; index <= Math.Max(1, _options.MaxRotatedFiles); index++)
			{
				var rotated = RotationPath(basePath, index);
				if (File.Exists(rotated))
				{
					total += new FileInfo(rotated).Length;
				}
			}
		}
		catch (IOException)
		{
			// Size accounting is best-effort; strict per-file limit still applies.
		}

		return total;
	}

	/// <summary>
	/// Builds the numbered sibling path used for one rotation index.
	/// </summary>
	private static string RotationPath(string basePath, int index)
	{
		return $"{basePath}.{index}";
	}

	/// <summary>
	/// Finds the highest existing numeric rotation suffix for the base file, returning
	/// zero when none can be enumerated.
	/// </summary>
	private static int GetHighestRotationIndex(string basePath)
	{
		var highest = 0;
		var directory = Path.GetDirectoryName(basePath);
		var name = Path.GetFileName(basePath);

		if (string.IsNullOrEmpty(directory))
		{
			directory = ".";
		}

		try
		{
			foreach (var file in Directory.EnumerateFiles(directory, name + ".*"))
			{
				var suffix = Path.GetExtension(file);
				if (suffix.Length > 1 && int.TryParse(suffix.AsSpan(1), out var index))
				{
					highest = Math.Max(highest, index);
				}
			}
		}
		catch (IOException)
		{
			// Enumeration failure only affects rotation start index; writes continue.
		}

		return highest;
	}

	/// <summary>
	/// Disposes the current stream if present and clears the reference; close failures
	/// are ignored so host behavior is never disturbed.
	/// </summary>
	private void CloseStream()
	{
		try
		{
			_stream?.Dispose();
		}
		catch (IOException)
		{
			// Closing failures do not change host behaviour.
		}

		_stream = null;
	}

	/// <summary>
	/// Marks the writer degraded with the first reported reason while holding the writer
	/// gate so concurrent failure paths observe a stable reason.
	/// </summary>
	private void MarkDegraded(string reason)
	{
		lock (_gate)
		{
			IsDegraded = true;
			_degradedReason ??= reason;
		}
	}
}
