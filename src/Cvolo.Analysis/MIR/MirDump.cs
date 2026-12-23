using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Deterministic managed inspection dump of admitted MIR products. Stable
/// text is emitted only for an exact verified or elaborated graph; an
/// unavailable lowering preserves its explicit kind, origin and reason.
/// Incidental object identity, dictionary iteration order and raw reference
/// values never enter the dump.
/// </summary>
internal static class MirDump
{
	internal static string Write(MirLoweringResult result, SourceOrigin? sourceOrigin = null, string? filePath = null, TextSpan? declarationSpan = null)
	{
		return result switch
		{
			MirLoweredBody lowered => Write(lowered.Body, sourceOrigin, filePath, declarationSpan),
			MirUnavailableBody unavailable => WriteUnavailable(unavailable, sourceOrigin, filePath, declarationSpan),
			_ => "MIR unavailable kind=Unknown origin=\"Unrecognized lowering result.\"" + Environment.NewLine
		};
	}

	internal static string Write(MirBody body, SourceOrigin? sourceOrigin = null, string? filePath = null, TextSpan? declarationSpan = null)
	{
		if (body.BodyInstanceId is not { } instance || instance.Revision != body.Revision
			|| body.EnvironmentId is not { } environment || body.GraphState == MirGraphState.Built)
		{
			return "MIR unavailable kind=InvalidGraph reason=\"Graph lacks sealed publication identity.\"" + Environment.NewLine;
		}

		var bodyText = new StringBuilder();
		WriteBodyContent(bodyText, body);
		var graphRevision = VerifiedPublicationBoundary.Hash(bodyText.ToString());
		var builder = new StringBuilder();
		builder.Append("MIR body ").Append(JsonSerializer.Serialize(body.Signature.DisplayName))
			.Append(" callable=").Append(body.Signature.Callable.ToDebugString()).AppendLine();
		builder.Append("  state=").Append(body.GraphState)
			.Append(" body-instance=body#").Append(instance.Source.Ordinal)
			.Append(" environment=environment(").Append(environment.Source.ResolutionKey).Append('|')
			.Append(environment.Source.SubstitutionKey).Append(')')
			.Append(" graph-revision=").Append(graphRevision).AppendLine();
		WriteSourceOrigin(builder, sourceOrigin, filePath, declarationSpan);
		builder.Append("  entry=B").Append(body.Entry.Ordinal).Append(" root=").Append(body.RootScope.Ordinal)
			.Append(" revision=").Append(graphRevision).AppendLine();
		builder.Append(bodyText);
		return builder.ToString();
	}

	/// <summary>
	/// Renders the exact deterministic graph content whose digest identifies
	/// this graph revision. No runtime object identity enters the text.
	/// </summary>
	private static void WriteBodyContent(StringBuilder builder, MirBody body)
	{
		builder.Append("  locals [").Append(body.Locals.Length).AppendLine("]");
		foreach (var local in body.Locals)
		{
			builder.Append("    ");
			WriteValue(builder, local, []);
			builder.AppendLine();
		}

		builder.Append("  scopes [").Append(body.Scopes.Length).AppendLine("]");
		foreach (var scope in body.Scopes.OrderBy(scope => scope.Id.Ordinal))
		{
			builder.Append("    ");
			WriteValue(builder, scope, []);
			builder.AppendLine();
		}

		builder.Append("  storage-shapes [").Append(body.StorageShapes.Count).AppendLine("]");
		foreach (var pair in body.StorageShapes.OrderBy(pair => pair.Key.ToDebugString(), StringComparer.Ordinal))
		{
			builder.Append("    ").Append(pair.Key.ToDebugString()).Append(" = ");
			WriteValue(builder, pair.Value, []);
			builder.AppendLine();
		}

		builder.Append("  blocks [").Append(body.Blocks.Length).AppendLine("]");
		foreach (var block in body.Blocks.OrderBy(block => block.Id.Ordinal))
		{
			builder.Append("    block B").Append(block.Id.Ordinal).Append(" scope=R").Append(block.Scope.Ordinal).AppendLine();
			builder.Append("      instructions [").Append(block.Instructions.Length).AppendLine("]");
			for (var ordinal = 0; ordinal < block.Instructions.Length; ordinal++)
			{
				builder.Append("        B").Append(block.Id.Ordinal).Append(':').Append(ordinal).Append(' ');
				WriteValue(builder, block.Instructions[ordinal], []);
				builder.AppendLine();
			}

			builder.Append("      terminator ");
			WriteValue(builder, block.Terminator, []);
			builder.AppendLine();
		}

		builder.Append("  obligations [").Append(body.CleanupActions.Length).AppendLine("]");
		foreach (var action in body.CleanupActions.OrderBy(action => action.Scope.Ordinal).ThenBy(action => action.Entry.Ordinal))
		{
			builder.Append("    ");
			WriteValue(builder, action, []);
			builder.AppendLine();
		}
	}

	/// <summary>
	/// Records the exact source provenance supplied by the tooling snapshot
	/// when that caller has it; direct analysis dumps remain unchanged.
	/// </summary>
	private static void WriteSourceOrigin(StringBuilder builder, SourceOrigin? sourceOrigin, string? filePath, TextSpan? declarationSpan)
	{
		if (sourceOrigin is null)
		{
			return;
		}

		builder.Append("  source-origin=").Append(sourceOrigin.Value);
		if (!string.IsNullOrEmpty(filePath))
		{
			builder.Append(" file=").Append(JsonSerializer.Serialize(filePath));
		}

		if (declarationSpan is { } span)
		{
			builder.Append(" span=").Append(span.Start).Append('+').Append(span.Length);
		}

		builder.AppendLine();
	}

	private static string WriteUnavailable(MirUnavailableBody unavailable, SourceOrigin? sourceOrigin, string? filePath, TextSpan? declarationSpan)
	{
		var builder = new StringBuilder();
		builder.Append("MIR unavailable kind=").Append(unavailable.Kind)
			.Append(" origin=").Append(FormatOrigin(unavailable.Origin))
			.Append(" reason=").Append(JsonSerializer.Serialize(unavailable.Reason)).AppendLine();
		WriteSourceOrigin(builder, sourceOrigin, filePath, declarationSpan);
		return builder.ToString();
	}

	private static void WriteValue(StringBuilder builder, object? value, HashSet<object> active)
	{
		switch (value)
		{
			case null:
				builder.Append("null");
				return;
			case TypeIdentity identity:
				builder.Append(identity.ToDebugString());
				return;
			case HirOrigin origin:
				builder.Append(FormatOrigin(origin));
				return;
			case MirGraphRevision:
				builder.Append("revision");
				return;
			case MirBodyInstanceId instance:
				builder.Append("body#").Append(instance.Source.Ordinal);
				return;
			case MirEnvironmentId environment:
				builder.Append("environment(").Append(environment.Source.ResolutionKey).Append('|')
					.Append(environment.Source.SubstitutionKey).Append(')');
				return;
			case MirBlockId block:
				builder.Append('B').Append(block.Ordinal);
				return;
			case MirValueId valueId:
				builder.Append("V(B").Append(valueId.Block.Ordinal).Append(',').Append(valueId.Ordinal).Append(')');
				return;
			case MirPlaceId placeId:
				builder.Append("P(B").Append(placeId.Block.Ordinal).Append(',').Append(placeId.Ordinal).Append(')');
				return;
			case MirFormatSinkId sinkId:
				builder.Append("S(B").Append(sinkId.Block.Ordinal).Append(',').Append(sinkId.Ordinal).Append(')');
				return;
			case MirEdgeId edgeId:
				builder.Append("E(B").Append(edgeId.Source.Ordinal).Append(',').Append(edgeId.Ordinal).Append(')');
				return;
			case MirExitSite site:
				builder.Append("exit(B").Append(site.Source.Ordinal).Append("->")
					.Append(site.Target is { } target ? $"B{target.Ordinal}" : "end").Append(')');
				return;
			case MirProgramPoint point:
				builder.Append("point(B").Append(point.Block.Ordinal).Append(',')
					.Append(point.OperationOrdinal is { } ordinal ? ordinal.ToString(CultureInfo.InvariantCulture) : "edge").Append(')');
				return;
			case HirBodyRevision:
				builder.Append("rev");
				return;
			case HirOperationId operationId:
				builder.Append('#').Append(operationId.Ordinal);
				return;
			case HirLocalId localId:
				builder.Append('L').Append(localId.Ordinal);
				return;
			case HirBodyInstanceId instanceId:
				builder.Append("body#").Append(instanceId.Ordinal);
				return;
			case HirEnvironmentId environmentId:
				builder.Append("environment(").Append(environmentId.ResolutionKey).Append('|')
					.Append(environmentId.SubstitutionKey).Append(')');
				return;
			case HirScopeId scopeId:
				builder.Append('S').Append(scopeId.Ordinal);
				return;
			case HirRegionId regionId:
				builder.Append('R').Append(regionId.Ordinal);
				return;
			case TextSpan span:
				builder.Append(span.Start).Append('+').Append(span.Length);
				return;
			case string text:
				builder.Append(JsonSerializer.Serialize(text));
				return;
			case char character:
				builder.Append(JsonSerializer.Serialize(character.ToString()));
				return;
			case bool boolean:
				builder.Append(boolean ? "true" : "false");
				return;
			case Enum enumeration:
				builder.Append(enumeration.GetType().Name).Append('.').Append(enumeration);
				return;
			case IFormattable formattable when value.GetType().IsPrimitive || value is decimal:
				builder.Append(formattable.ToString(null, CultureInfo.InvariantCulture));
				return;
			case ITuple tuple:
				builder.Append('(');
				for (var index = 0; index < tuple.Length; index++)
				{
					if (index != 0)
					{
						builder.Append(',');
					}

					WriteValue(builder, tuple[index], active);
				}

				builder.Append(')');
				return;
		}

		if (value is IDictionary dictionary)
		{
			var entries = new List<(string Key, object? Item)>();
			foreach (DictionaryEntry entry in dictionary)
			{
				entries.Add((KeyText(entry.Key), entry.Value));
			}

			entries.Sort((left, right) => StringComparer.Ordinal.Compare(left.Key, right.Key));
			builder.Append('{');
			for (var index = 0; index < entries.Count; index++)
			{
				if (index != 0)
				{
					builder.Append(',');
				}

				builder.Append(entries[index].Key).Append(':');
				WriteValue(builder, entries[index].Item, active);
			}

			builder.Append('}');
			return;
		}

		if (value is IEnumerable sequence)
		{
			builder.Append('[');
			var first = true;
			foreach (var item in sequence)
			{
				if (!first)
				{
					builder.Append(',');
				}

				first = false;
				WriteValue(builder, item, active);
			}

			builder.Append(']');
			return;
		}

		var type = value.GetType();
		if (!active.Add(value))
		{
			builder.Append("<cycle>");
			return;
		}

		try
		{
			builder.Append(type.Name).Append('{');
			var properties = type.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
				.Where(property => property.GetIndexParameters().Length == 0 && property.Name != "EqualityContract"
					&& property.GetMethod is not null)
				.OrderBy(property => property.Name, StringComparer.Ordinal).ToArray();
			for (var index = 0; index < properties.Length; index++)
			{
				if (index != 0)
					builder.Append(';');

				builder.Append(properties[index].Name).Append('=');
				WriteValue(builder, properties[index].GetValue(value), active);
			}

			builder.Append('}');
		}
		finally
		{
			active.Remove(value);
		}
	}

	private static string KeyText(object? key)
	{
		var builder = new StringBuilder();
		WriteValue(builder, key, []);
		return builder.ToString();
	}

	private static string FormatOrigin(HirOrigin origin)
	{
		return FormatOrigin(origin, new HashSet<HirOrigin>(ReferenceEqualityComparer.Instance));
	}

	private static string FormatOrigin(HirOrigin origin, HashSet<HirOrigin> active)
	{
		if (!active.Add(origin))
			return "<cycle>";

		try
		{
			var span = origin.Span;
			var prefix = $"origin({JsonSerializer.Serialize(origin.FilePath)}:{span.Start}+{span.Length}";
			return origin switch
			{
				HirWrittenOrigin => prefix + ")",
				HirGeneratedOrigin generated =>
					prefix + $",generated={generated.Purpose}/{generated.Role},trigger={FormatOrigin(generated.TriggerOrigin, active)})",
				HirInstantiatedOrigin instantiated => prefix
					+ $",instantiated={JsonSerializer.Serialize(instantiated.InstanceKey.ToDebugString())}"
					+ $",definition={FormatOrigin(instantiated.Definition, active)}"
					+ (instantiated.DemandOrigin is { } demand ? $",demand={FormatOrigin(demand, active)}" : string.Empty)
					+ ")",
				HirDefaultedOrigin defaulted => prefix
					+ $",default={defaulted.ParameterOrdinal}"
					+ $",parameter={FormatOrigin(defaulted.ParameterOrigin, active)}"
					+ $",call={FormatOrigin(defaulted.CallOrigin, active)})",
				_ => prefix + ")"
			};
		}
		finally
		{
			active.Remove(origin);
		}
	}
}
