using System.Buffers;
using System.Text.Json;
using Cvolo.Observability.Abstractions;

namespace Cvolo.Observability;

/// <summary>
/// Canonical v4.1 JSONL envelope codec: schemaVersion 2, schemaMinor 1.
/// Absent fields are omitted — never filled with fabricated values. Legacy aliases
/// (<c>sequence</c>, <c>durationUs</c>) are accepted only by the reader, never written.
/// </summary>
public static class EventJson
{
	/// <summary>
	/// Major envelope schema version written into every serialized line.
	/// </summary>
	public const int SchemaVersion = 2;

	/// <summary>
	/// Minor envelope schema version written into every serialized line.
	/// </summary>
	public const int SchemaMinor = 1;

	/// <summary>
	/// Serializes one stamped event as a single UTF-8 JSONL record without a trailing
	/// newline.
	/// </summary>
	public static byte[] SerializeLine(in StampedEvent stamped, ObservabilityIdentity identity, string clockId)
	{
		var buffer = new ArrayBufferWriter<byte>();

		using (var writer = new Utf8JsonWriter(buffer))
		{
			WriteEnvelope(writer, stamped, identity, clockId);
		}

		return buffer.WrittenSpan.ToArray();
	}

	/// <summary>
	/// Writes the canonical JSONL envelope in fixed wire order with absent optional fields
	/// omitted, delegating event metadata and typed RPC objects to focused helpers.
	/// </summary>
	/// <remarks>
	/// Property order, timestamp formatting, and the RPC number/string distinction are
	/// part of schema v2 compatibility and are preserved across the decomposition.
	/// </remarks>
	public static void WriteEnvelope(Utf8JsonWriter writer, in StampedEvent stamped, ObservabilityIdentity identity, string clockId)
	{
		writer.WriteStartObject();
		WriteEnvelopeHeader(writer, stamped, identity, clockId);
		WriteEventFields(writer, stamped.Event);
		writer.WriteEndObject();
	}

	/// <summary>
	/// Writes the immutable envelope identity and timing prefix before any optional event
	/// payload fields, preserving the schema property order.
	/// </summary>
	private static void WriteEnvelopeHeader(
		Utf8JsonWriter writer,
		in StampedEvent stamped,
		ObservabilityIdentity identity,
		string clockId)
	{
		writer.WriteNumber("schemaVersion", SchemaVersion);
		writer.WriteNumber("schemaMinor", SchemaMinor);
		writer.WriteString("emitter", identity.Emitter);
		writer.WriteString("emitterInstanceId", identity.EmitterInstanceId);
		writer.WriteString("sessionId", identity.SessionId);
		writer.WriteString("serverInstanceId", identity.ServerInstanceId);
		writer.WriteNumber("recordingEpoch", stamped.RecordingEpoch);
		writer.WriteNumber("producerSequence", stamped.ProducerSequence);
		writer.WriteString("timestampUtc", new DateTime(stamped.TimestampUtcTicks, DateTimeKind.Utc));
		writer.WriteNumber("monotonicTicks", stamped.MonotonicTicks);
		writer.WriteString("clockId", clockId);
		writer.WriteString("event", stamped.Event.Event);
	}

	/// <summary>
	/// Writes optional event metadata in canonical property order, omitting absent values
	/// and delegating RPC and attribute objects to their own writers.
	/// </summary>
	private static void WriteEventFields(Utf8JsonWriter writer, in CompilerEvent evt)
	{
		WriteStringIfPresent(writer, "stage", evt.Stage);
		WriteStringIfPresent(writer, "outcome", evt.Outcome);
		WriteStringIfPresent(writer, "reason", evt.Reason);

		if (evt.ElapsedUs is { } elapsedUs)
		{
			writer.WriteNumber("elapsedUs", elapsedUs);
		}

		WriteStringIfPresent(writer, "operationId", evt.OperationId);
		WriteStringIfPresent(writer, "parentOperationId", evt.ParentOperationId);
		WriteStringIfPresent(writer, "requestUid", evt.RequestUid);

		if (evt.RpcRequestId is { } rpcRequestId)
		{
			WriteRpcRequestId(writer, rpcRequestId);
		}

		WriteStringIfPresent(writer, "analysisId", evt.AnalysisId);
		WriteStringIfPresent(writer, "snapshotId", evt.SnapshotId);
		WriteStringIfPresent(writer, "indexId", evt.IndexId);
		WriteStringIfPresent(writer, "generationId", evt.GenerationId);
		WriteStringIfPresent(writer, "documentSessionId", evt.DocumentSessionId);

		if (evt.DocumentVersion is { } documentVersion)
		{
			writer.WriteNumber("documentVersion", documentVersion);
		}

		WriteStringIfPresent(writer, "clientActionId", evt.ClientActionId);

		if (evt.Attributes is { Count: > 0 } attributes)
		{
			WriteAttributes(writer, attributes);
		}
	}

	/// <summary>
	/// Writes the typed rpcRequestId object while preserving whether the protocol value is
	/// encoded as a JSON number or a JSON string.
	/// </summary>
	private static void WriteRpcRequestId(Utf8JsonWriter writer, in RpcRequestId rpcRequestId)
	{
		writer.WriteStartObject("rpcRequestId");
		writer.WriteString("type", rpcRequestId.Type);

		if (rpcRequestId.IsNumber)
		{
			// Preserve the protocol JSON type: numbers stay JSON numbers.
			writer.WritePropertyName("value");
			writer.WriteRawValue(rpcRequestId.Value, skipInputValidation: false);
		}
		else
		{
			writer.WriteString("value", rpcRequestId.Value);
		}

		writer.WriteEndObject();
	}

	/// <summary>
	/// Writes non-empty attribute pairs in their existing order as a JSON object.
	/// </summary>
	private static void WriteAttributes(
		Utf8JsonWriter writer,
		IReadOnlyList<KeyValuePair<string, string>> attributes)
	{
		writer.WriteStartObject("attributes");

		foreach (var pair in attributes)
		{
			writer.WriteString(pair.Key, pair.Value);
		}

		writer.WriteEndObject();
	}

	/// <summary>
	/// Serializes one stamped event as UTF-8 bytes including the JSONL record terminator.
	/// </summary>
	public static byte[] SerializeLineWithNewline(in StampedEvent stamped, ObservabilityIdentity identity, string clockId)
	{
		var line = SerializeLine(stamped, identity, clockId);
		var withNewline = new byte[line.Length + 1];
		line.CopyTo(withNewline, 0);
		withNewline[^1] = (byte)'\n';

		return withNewline;
	}

	/// <summary>
	/// Writes a string property only when the value is non-null so absent envelope fields
	/// stay omitted from the JSON line.
	/// </summary>
	private static void WriteStringIfPresent(Utf8JsonWriter writer, string name, string? value)
	{
		if (value is not null)
		{
			writer.WriteString(name, value);
		}
	}
}
