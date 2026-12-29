using System.Text.Json;
using Cvolo.Observability.Abstractions;

namespace Cvolo.Observability;

/// <summary>
/// One parsed JSONL trace line; raw text is preserved for auditability.
/// </summary>
public sealed class TraceEventRecord
{
	/// <summary>
	/// One-based source line number in the JSONL input.
	/// </summary>
	public required int LineNumber { get; init; }

	/// <summary>
	/// Verbatim source line before JSON parsing.
	/// </summary>
	public required string RawJson { get; init; }

	/// <summary>
	/// Envelope schema major version read from the line.
	/// </summary>
	public long SchemaVersion { get; init; } = EventJson.SchemaVersion;

	/// <summary>
	/// Envelope schema minor version read from the line, or zero when absent or invalid.
	/// </summary>
	public long SchemaMinor { get; init; }

	/// <summary>
	/// Emitter component that produced the event, when present.
	/// </summary>
	public string? Emitter { get; init; }

	/// <summary>
	/// Identifier of the emitting process or writer run, when present.
	/// </summary>
	public string? EmitterInstanceId { get; init; }

	/// <summary>
	/// Canonical event code after legacy drop-event mapping, when present.
	/// </summary>
	public string? Event { get; init; }

	/// <summary>
	/// Producer-local sequence assigned at event acceptance, when present.
	/// </summary>
	public long? ProducerSequence { get; init; }

	/// <summary>
	/// Recording epoch in force when the event was emitted, when present.
	/// </summary>
	public long? RecordingEpoch { get; init; }

	/// <summary>
	/// Wall-clock UTC timestamp as recorded text, when present.
	/// </summary>
	public string? TimestampUtc { get; init; }

	/// <summary>
	/// Monotonic clock ticks at emit time, when present.
	/// </summary>
	public long? MonotonicTicks { get; init; }

	/// <summary>
	/// Identifier of the clock domain used for the monotonic timestamp, when present.
	/// </summary>
	public string? ClockId { get; init; }

	/// <summary>
	/// Tooling stage or pipeline phase attached to the event, when present.
	/// </summary>
	public string? Stage { get; init; }

	/// <summary>
	/// Structured machine outcome of the event, when present.
	/// </summary>
	public string? Outcome { get; init; }

	/// <summary>
	/// Structured machine reason code attached to the event, when present.
	/// </summary>
	public string? Reason { get; init; }

	/// <summary>
	/// Elapsed duration in microseconds, when present.
	/// </summary>
	public long? ElapsedUs { get; init; }

	/// <summary>
	/// Identifier of the operation span associated with the event, when present.
	/// </summary>
	public string? OperationId { get; init; }

	/// <summary>
	/// Identifier of the parent operation span, when present.
	/// </summary>
	public string? ParentOperationId { get; init; }

	/// <summary>
	/// Generated correlation identifier for one request/response exchange, when present.
	/// </summary>
	public string? RequestUid { get; init; }

	/// <summary>
	/// Typed protocol RPC request identifier, when present.
	/// </summary>
	public RpcRequestId? RpcRequestId { get; init; }

	/// <summary>
	/// Analysis-session identifier attached to semantic work, when present.
	/// </summary>
	public string? AnalysisId { get; init; }

	/// <summary>
	/// Snapshot identifier attached to document analysis, when present.
	/// </summary>
	public string? SnapshotId { get; init; }

	/// <summary>
	/// Document-session identifier shared by edits in one editing session, when present.
	/// </summary>
	public string? DocumentSessionId { get; init; }

	/// <summary>
	/// Document version number reported with the event, when present.
	/// </summary>
	public long? DocumentVersion { get; init; }

	/// <summary>
	/// Whether a documented legacy alias was resolved while reading this line.
	/// </summary>
	public bool UsedLegacyAlias { get; init; }

	/// <summary>
	/// Unrecognized fields preserved for minor-safe round-trips.
	/// </summary>
	public Dictionary<string, JsonElement> UnknownFields { get; } = [];

	/// <summary>
	/// Whether the event code was absent from the supplied catalog; never reinterpreted.
	/// </summary>
	public bool UnknownEvent { get; set; }
}

/// <summary>
/// A line that failed JSON parsing, such as a crash tail or malformed record.
/// </summary>
/// <param name="LineNumber">
/// One-based source line number in the JSONL input.
/// </param>
/// <param name="Reason">
/// Stable corruption reason code with details.
/// </param>
/// <param name="Snippet">
/// Bounded raw line excerpt for diagnostics.
/// </param>
public sealed record TraceCorruption(int LineNumber, string Reason, string Snippet);

/// <summary>
/// A field present on a trace line whose JSON type did not match the envelope contract;
/// reported without failing the line.
/// </summary>
/// <param name="LineNumber">
/// One-based source line number in the JSONL input.
/// </param>
/// <param name="Field">
/// Field name that failed type validation.
/// </param>
/// <param name="ExpectedType">
/// Expected type description for the field.
/// </param>
public sealed record TraceFieldError(int LineNumber, string Field, string ExpectedType);

/// <summary>
/// Accumulated result of reading one JSONL trace, including parsed events and tolerant
/// diagnostics.
/// </summary>
public sealed class TraceReadResult
{
	/// <summary>
	/// Parsed event records in source order, including raw records for unsupported majors.
	/// </summary>
	public List<TraceEventRecord> Events { get; } = [];

	/// <summary>
	/// Lines that could not be parsed as JSON objects.
	/// </summary>
	public List<TraceCorruption> Corrupted { get; } = [];

	/// <summary>
	/// Field-level type errors reported without dropping the containing line.
	/// </summary>
	public List<TraceFieldError> FieldErrors { get; } = [];

	/// <summary>
	/// Whether any line declared an unsupported schema major version.
	/// </summary>
	public bool UnsupportedMajor { get; set; }

	/// <summary>
	/// Highest schema minor version observed among parsed lines, when present.
	/// </summary>
	public long? HighestSchemaMinor { get; set; }

	/// <summary>
	/// Distinct event codes absent from the supplied catalog, when a catalog was provided.
	/// </summary>
	public List<string> UnknownEventNames { get; } = [];

	/// <summary>
	/// Number of legacy <c>logging.dropped</c> lines mapped to the canonical drop event.
	/// </summary>
	public int LegacyDropLines { get; set; }

	/// <summary>
	/// Sorts events into emitter groups, each ordered by producerSequence (file order can
	/// differ from producer order).
	/// </summary>
	public ILookup<string?, TraceEventRecord> ByEmitterOrdered()
	{
		var ordered = Events
			.GroupBy(evt => evt.Emitter, StringComparer.Ordinal)
			.SelectMany(OrderGroupByProducer)
			.ToList();

		return ordered.ToLookup(evt => evt.Emitter, StringComparer.Ordinal);
	}

	/// <summary>
	/// Orders one emitter group by producer sequence with line number as the deterministic
	/// tie-breaker; isolates ordering from the grouping pipeline.
	/// </summary>
	private static IEnumerable<TraceEventRecord> OrderGroupByProducer(IGrouping<string?, TraceEventRecord> group)
	{
		return group
			.OrderBy(evt => evt.ProducerSequence ?? long.MaxValue)
			.ThenBy(evt => evt.LineNumber);
	}

	/// <summary>
	/// Producer-sequence ranges missing inside each emitter's observed min..max span
	/// (drops, corruption, or torn files).
	/// </summary>
	public IReadOnlyList<(string? Emitter, long FirstMissing, long LastMissing, long Count)> SequenceGaps()
	{
		var gaps = new List<(string?, long, long, long)>();

		foreach (var group in Events.GroupBy(evt => evt.Emitter, StringComparer.Ordinal))
		{
			var sequences = ObservedSequences(group);
			if (sequences.Count < 2)
				continue;

			var expected = sequences[0];

			foreach (var sequence in sequences)
			{
				if (sequence > expected)
				{
					gaps.Add((group.Key, expected, sequence - 1, sequence - expected));
				}

				expected = sequence + 1;
			}
		}

		return gaps;
	}

	/// <summary>
	/// Collects the distinct observed producer sequences for one emitter in ascending
	/// order, ignoring records that carry no sequence.
	/// </summary>
	private static List<long> ObservedSequences(IEnumerable<TraceEventRecord> group)
	{
		return group
			.Where(evt => evt.ProducerSequence is not null)
			.Select(evt => evt.ProducerSequence!.Value)
			.Distinct()
			.OrderBy(sequence => sequence)
			.ToList();
	}

	/// <summary>
	/// Operation ids with operation.started but no terminal, such as a crashed session.
	/// </summary>
	public IReadOnlyList<string> UnterminatedOperations()
	{
		var started = new HashSet<string>(StringComparer.Ordinal);
		var ended = new HashSet<string>(StringComparer.Ordinal);

		foreach (var evt in Events)
		{
			if (evt.OperationId is not { } operationId)
				continue;

			if (evt.Event is "operation.started")
			{
				started.Add(operationId);
			}
			else if (evt.Event is "operation.completed" or "operation.faulted" or "operation.cancelled")
			{
				ended.Add(operationId);
			}
		}

		started.ExceptWith(ended);

		return [.. started];
	}
}

/// <summary>
/// Tolerant JSONL trace reader: rejects unknown major schema, keeps unknown minor-safe
/// fields, flags unknown events and outcomes instead of guessing, resolves documented
/// legacy aliases, and reports corrupted tails line-by-line.
/// </summary>
public static class JsonlTraceReader
{
	/// <summary>
	/// Envelope property names recognized by the reader.
	/// </summary>
	private static readonly HashSet<string> _knownEnvelopeFields = new(StringComparer.Ordinal)
	{
		"schemaVersion", "schemaMinor", "emitter", "emitterInstanceId", "sessionId", "serverInstanceId",
		"recordingEpoch", "producerSequence", "timestampUtc", "monotonicTicks", "clockId", "event",
		"stage", "outcome", "reason", "elapsedUs", "operationId", "parentOperationId", "requestUid",
		"rpcRequestId", "analysisId", "snapshotId", "indexId", "generationId", "documentSessionId",
		"documentVersion", "clientActionId", "attributes",
		// legacy aliases handled explicitly:
		"sequence", "durationUs", "requestId", "level", "component", "processId", "documentId",
	};

	/// <summary>
	/// Reads and parses a JSONL trace file, optionally marking event codes missing from
	/// the supplied catalog.
	/// </summary>
	public static TraceReadResult ReadFile(string path, EventCatalog? catalog = null)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(path);
		using var reader = new StreamReader(path);

		return ReadLines(reader, catalog);
	}

	/// <summary>
	/// Reads and parses JSONL trace text, optionally marking event codes missing from the
	/// supplied catalog.
	/// </summary>
	public static TraceReadResult ReadText(string text, EventCatalog? catalog = null)
	{
		ArgumentNullException.ThrowIfNull(text);
		using var reader = new StringReader(text);

		return ReadLines(reader, catalog);
	}

	/// <summary>
	/// Reads lines until end-of-stream, skips whitespace-only lines, and parses every
	/// non-empty line into the shared trace result.
	/// </summary>
	public static TraceReadResult ReadLines(TextReader reader, EventCatalog? catalog = null)
	{
		ArgumentNullException.ThrowIfNull(reader);
		var result = new TraceReadResult();
		var lineNumber = 0;
		string? line;

		while ((line = reader.ReadLine()) is not null)
		{
			lineNumber++;

			if (string.IsNullOrWhiteSpace(line))
				continue;

			ParseLine(line, lineNumber, result, catalog);
		}

		return result;
	}

	/// <summary>
	/// Parses one non-blank JSONL line into the result, routing schema rejection,
	/// corruption, field errors, unknown fields, and catalog flags as separate steps.
	/// </summary>
	/// <remarks>
	/// Schema version validation runs before any record field is interpreted, and
	/// malformed or unsupported lines never abort the rest of the trace.
	/// </remarks>
	private static void ParseLine(string line, int lineNumber, TraceReadResult result, EventCatalog? catalog)
	{
		JsonDocument document;

		try
		{
			document = JsonDocument.Parse(line);
		}
		catch (JsonException ex)
		{
			result.Corrupted.Add(new TraceCorruption(lineNumber, $"invalid_json:{ex.Message}", Snippet(line)));

			return;
		}

		using (document)
		{
			var root = document.RootElement;
			if (root.ValueKind != JsonValueKind.Object)
			{
				result.Corrupted.Add(new TraceCorruption(lineNumber, "not_an_object", Snippet(line)));

				return;
			}

			// schemaVersion first: unknown major means "refuse interpretation, keep raw".
			if (!TryReadSchemaVersion(root, line, lineNumber, result, out var schemaVersion))
				return;

			var record = ReadEventRecord(root, line, lineNumber, result, schemaVersion);
			PreserveUnknownFields(root, record);
			ApplyCatalogFlags(record, result, catalog);
			result.Events.Add(record);
		}
	}

	/// <summary>
	/// Reads and validates the envelope schema major version before any event fields are
	/// interpreted; unsupported majors record the raw line and stop line parsing.
	/// </summary>
	/// <returns>
	/// <see langword="true"/> when parsing should continue; <see langword="false"/> when
	/// the major version was unsupported and the raw event record was already recorded.
	/// </returns>
	private static bool TryReadSchemaVersion(
		JsonElement root,
		string rawLine,
		int lineNumber,
		TraceReadResult result,
		out long schemaVersion)
	{
		schemaVersion = EventJson.SchemaVersion;

		if (!root.TryGetProperty("schemaVersion", out var versionElement))
		{
			result.FieldErrors.Add(new TraceFieldError(lineNumber, "schemaVersion", "number(required)"));

			return true;
		}

		var parsedVersion = ExpectInt64(versionElement, "schemaVersion", result, lineNumber);
		if (parsedVersion is not { } versionValue)
			return true;

		schemaVersion = versionValue;

		if (versionValue == EventJson.SchemaVersion)
			return true;

		result.UnsupportedMajor = true;
		result.Events.Add(new TraceEventRecord
		{
			LineNumber = lineNumber,
			RawJson = rawLine,
			SchemaVersion = versionValue,
		});

		return false;
	}

	/// <summary>
	/// Materializes one trace record from a supported-schema root, applying legacy aliases
	/// and recording tolerant field errors in the established parse order.
	/// </summary>
	private static TraceEventRecord ReadEventRecord(
		JsonElement root,
		string rawLine,
		int lineNumber,
		TraceReadResult result,
		long schemaVersion)
	{
		var usedLegacy = false;

		if (TryGetInt64(root, "schemaMinor", out var schemaMinor, result, lineNumber))
		{
			result.HighestSchemaMinor = Math.Max(result.HighestSchemaMinor ?? 0, schemaMinor);
		}

		// Known fields with tolerant types.
		var emitter = GetString(root, "emitter", result, lineNumber);
		var emitterInstanceId = GetString(root, "emitterInstanceId", result, lineNumber);
		var evtName = GetString(root, "event", result, lineNumber);

		// Legacy aliases: sequence→producerSequence, durationUs→elapsedUs.
		var producerSequence = ReadProducerSequence(root, result, lineNumber, out var usedSequenceAlias);
		usedLegacy |= usedSequenceAlias;

		var elapsedUs = ReadElapsedUs(root, result, lineNumber, ref usedLegacy);

		// requestId (legacy) is deliberately NOT mapped: v4.1 keeps rpcRequestId typed.

		if (evtName == "logging.dropped")
		{
			evtName = "trace.events_dropped";
			result.LegacyDropLines++;
			usedLegacy = true;
		}

		return new TraceEventRecord
		{
			LineNumber = lineNumber,
			RawJson = rawLine,
			SchemaVersion = schemaVersion,
			// Invariant: the duplicate tolerant read preserves the existing field-error
			// emission behavior for malformed schemaMinor values.
			SchemaMinor = TryGetInt64(root, "schemaMinor", out var minorOut, result, lineNumber) ? minorOut : 0,
			Emitter = emitter,
			EmitterInstanceId = emitterInstanceId,
			Event = evtName,
			ProducerSequence = producerSequence,
			RecordingEpoch = GetNullableInt64(root, "recordingEpoch", result, lineNumber),
			TimestampUtc = GetString(root, "timestampUtc", result, lineNumber),
			MonotonicTicks = GetNullableInt64(root, "monotonicTicks", result, lineNumber),
			ClockId = GetString(root, "clockId", result, lineNumber),
			Stage = GetString(root, "stage", result, lineNumber),
			Outcome = GetString(root, "outcome", result, lineNumber),
			Reason = GetString(root, "reason", result, lineNumber),
			ElapsedUs = elapsedUs,
			OperationId = GetString(root, "operationId", result, lineNumber),
			ParentOperationId = GetString(root, "parentOperationId", result, lineNumber),
			RequestUid = GetString(root, "requestUid", result, lineNumber),
			RpcRequestId = ReadRpcRequestId(root, result, lineNumber),
			AnalysisId = GetString(root, "analysisId", result, lineNumber),
			SnapshotId = GetString(root, "snapshotId", result, lineNumber),
			DocumentSessionId = GetString(root, "documentSessionId", result, lineNumber),
			DocumentVersion = GetNullableInt64(root, "documentVersion", result, lineNumber),
			UsedLegacyAlias = usedLegacy,
		};
	}

	/// <summary>
	/// Reads producerSequence with the legacy sequence fallback and reports alias use only
	/// when the fallback produced a valid number.
	/// </summary>
	private static long? ReadProducerSequence(
		JsonElement root,
		TraceReadResult result,
		int lineNumber,
		out bool usedLegacy)
	{
		usedLegacy = false;

		if (root.TryGetProperty("producerSequence", out var element))
			return ExpectInt64(element, "producerSequence", result, lineNumber);

		if (!root.TryGetProperty("sequence", out var legacyElement))
			return null;

		var value = ExpectInt64(legacyElement, "sequence", result, lineNumber);
		usedLegacy = value is not null;

		return value;
	}

	/// <summary>
	/// Reads elapsedUs with the legacy durationUs fallback while preserving the existing
	/// rule that a present legacy duration marks the line as legacy.
	/// </summary>
	private static long? ReadElapsedUs(
		JsonElement root,
		TraceReadResult result,
		int lineNumber,
		ref bool usedLegacy)
	{
		if (root.TryGetProperty("elapsedUs", out var element))
			return ExpectInt64(element, "elapsedUs", result, lineNumber);

		if (!root.TryGetProperty("durationUs", out var legacyElement))
			return null;

		var value = ExpectInt64(legacyElement, "durationUs", result, lineNumber);
		usedLegacy = true;

		return value;
	}

	/// <summary>
	/// Clones unrecognized envelope fields so minor-schema data survives parsing without
	/// being interpreted as known trace metadata.
	/// </summary>
	private static void PreserveUnknownFields(JsonElement root, TraceEventRecord record)
	{
		// Preserve unknown minor-safe fields.
		foreach (var property in root.EnumerateObject())
		{
			if (!_knownEnvelopeFields.Contains(property.Name))
			{
				record.UnknownFields[property.Name] = property.Value.Clone();
			}
		}
	}

	/// <summary>
	/// Marks events missing from the attached catalog and records each unknown code once;
	/// without a catalog, unknownness is left unset by design.
	/// </summary>
	private static void ApplyCatalogFlags(
		TraceEventRecord record,
		TraceReadResult result,
		EventCatalog? catalog)
	{
		// Catalog flags: unknown event codes are flagged, not reinterpreted.
		// Without a catalog, unknownness is unknown — do not invent flags.
		if (catalog is null || record.Event is null)
			return;

		if (catalog.TryGet(record.Event, out _))
			return;

		record.UnknownEvent = true;

		if (!result.UnknownEventNames.Contains(record.Event, StringComparer.Ordinal))
		{
			result.UnknownEventNames.Add(record.Event);
		}
	}

	/// <summary>
	/// Reads the optional typed RPC request id, preserving number/string JSON kinds and
	/// reporting field errors without discarding the rest of the line.
	/// </summary>
	private static RpcRequestId? ReadRpcRequestId(JsonElement root, TraceReadResult result, int lineNumber)
	{
		if (!root.TryGetProperty("rpcRequestId", out var element))
			return null;

		if (element.ValueKind != JsonValueKind.Object)
		{
			result.FieldErrors.Add(new TraceFieldError(lineNumber, "rpcRequestId", "object{type,value}"));

			return null;
		}

		if (!element.TryGetProperty("type", out var typeElement))
		{
			result.FieldErrors.Add(new TraceFieldError(lineNumber, "rpcRequestId", "object{type,value}"));

			return null;
		}

		if (!element.TryGetProperty("value", out var valueElement))
		{
			result.FieldErrors.Add(new TraceFieldError(lineNumber, "rpcRequestId", "object{type,value}"));

			return null;
		}

		var type = typeElement.GetString();
		if (type is "number")
		{
			return valueElement.ValueKind switch
			{
				JsonValueKind.Number => RpcRequestId.Number(valueElement.GetRawText()),
				JsonValueKind.String => RpcRequestId.Number(valueElement.GetString()!),
				_ => ReportBadRpc(),
			};
		}

		if (type is "string" && valueElement.ValueKind == JsonValueKind.String)
			return RpcRequestId.Text(valueElement.GetString()!);

		result.FieldErrors.Add(new TraceFieldError(lineNumber, "rpcRequestId.value", "type-consistent"));

		return null;

		// <summary>
		// Records an invalid RPC number value and returns no typed id.
		// </summary>
		RpcRequestId? ReportBadRpc()
		{
			result.FieldErrors.Add(new TraceFieldError(lineNumber, "rpcRequestId.value", "number"));

			return null;
		}
	}

	/// <summary>
	/// Reads an optional Int64 property, reporting a field error for wrong types and
	/// returning false when the property is absent or invalid.
	/// </summary>
	private static bool TryGetInt64(JsonElement root, string name, out long value, TraceReadResult result, int lineNumber)
	{
		value = 0;

		if (!root.TryGetProperty(name, out var element))
			return false;

		var parsed = ExpectInt64(element, name, result, lineNumber);
		if (parsed is { } longValue)
		{
			value = longValue;

			return true;
		}

		return false;
	}

	/// <summary>
	/// Reads an optional nullable Int64 property, letting <see cref="ExpectInt64"/> report
	/// wrong-type errors and returning null when the property is absent or invalid.
	/// </summary>
	private static long? GetNullableInt64(JsonElement root, string name, TraceReadResult result, int lineNumber)
	{
		return root.TryGetProperty(name, out var element)
			? ExpectInt64(element, name, result, lineNumber)
			: null;
	}

	/// <summary>
	/// Requires a JSON number convertible to Int64, recording a field error and returning
	/// null for non-number values or values outside the Int64 range.
	/// </summary>
	private static long? ExpectInt64(JsonElement element, string field, TraceReadResult result, int lineNumber)
	{
		if (element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out var value))
			return value;

		result.FieldErrors.Add(new TraceFieldError(lineNumber, field, "number"));

		return null;
	}

	/// <summary>
	/// Reads an optional string property, recording a field error when it exists with a
	/// non-string value and returning null when absent or invalid.
	/// </summary>
	private static string? GetString(JsonElement root, string name, TraceReadResult result, int lineNumber)
	{
		if (!root.TryGetProperty(name, out var element))
			return null;

		if (element.ValueKind == JsonValueKind.String)
			return element.GetString();

		result.FieldErrors.Add(new TraceFieldError(lineNumber, name, "string"));

		return null;
	}

	/// <summary>
	/// Returns the raw line truncated to 120 characters with an ellipsis for corruption
	/// diagnostics.
	/// </summary>
	private static string Snippet(string line)
	{
		return line.Length <= 120 ? line : line[..120] + "…";
	}
}
