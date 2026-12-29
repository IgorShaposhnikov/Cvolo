using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Cvolo.Analysis.Queries;
using Cvolo.Analysis.Resolution;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.HIR;

/// <summary>
/// Deterministic managed inspection dump of published HIR products. It reads
/// only the frozen body snapshot and never invokes a backend, resolver or
/// mutable symbol table. The text is developer diagnostics, not a public
/// machine schema or a substitute for structural verification.
/// </summary>
internal static class HirDump
{
	/// <summary>
	/// Writes a deterministic developer dump for a published body result.
	/// </summary>
	internal static string Write(HirBodyResult? result, InspectionDumpIdentity? identity = null)
	{
		var builder = new StringBuilder();

		switch (result)
		{
			case HirConcreteBody concrete:
				WriteBody(builder, concrete.Body, identity);

				break;

			case HirUnavailableBody unavailable:
				builder.Append("HIR unavailable kind=").Append(unavailable.Kind)
					.Append(" status=recovery concrete=false verified=false")
					.Append(" origin=").Append(FormatOrigin(unavailable.Origin)).AppendLine();
				identity?.Write(builder);

				foreach (var diagnostic in unavailable.Diagnostics)
				{
					builder.Append("  diagnostic ").Append(diagnostic.Id).Append(' ')
						.Append(FormatOrigin(diagnostic.Origin)).Append(' ')
						.Append(JsonSerializer.Serialize(diagnostic.Message)).AppendLine();
				}

				break;

			default:
				builder.Append("HIR missing status=unavailable concrete=false verified=false").AppendLine();
				identity?.Write(builder);

				break;
		}

		return builder.ToString();
	}

	/// <summary>
	/// Writes the complete header, collections, and operations of a concrete body.
	/// </summary>
	private static void WriteBody(StringBuilder builder, HirBody body, InspectionDumpIdentity? identity)
	{
		builder.Append("HIR body ").Append(JsonSerializer.Serialize(body.Signature.DisplayName))
			.Append(" callable=").Append(body.Signature.Callable.ToDebugString())
			.Append(" status=concrete concrete=true").AppendLine();
		identity?.Write(builder);
		builder.Append("  publication-status=").Append(body.Status).AppendLine();
		WriteLabeled(builder, "  body-instance", body.BodyInstanceId);
		WriteLabeled(builder, "  environment", body.EnvironmentId);
		WriteLabeled(builder, "  declaration-environment", body.DeclarationEnvironment);
		WriteLabeled(builder, "  substitution", body.Substitution);
		WriteLabeled(builder, "  parameters", body.Parameters);
		WriteLabeled(builder, "  signature", body.Signature);
		WriteLabeled(builder, "  native-export", body.NativeExport);
		WriteLabeled(builder, "  receiver", body.Receiver);
		WriteLabeled(builder, "  lambda-origin", body.LambdaOrigin);
		WriteLabeled(builder, "  capture-slots", body.CaptureSlots);
		WriteLabeled(builder, "  forwarding-thunk", body.ForwardingThunk);
		builder.Append("  allows-unsafe=").Append(body.AllowsUnsafe)
			.Append(" native-integer-bits=").Append(body.NativeIntegerBits).AppendLine();
		WriteLabeled(builder, "  constructor-owner", body.ConstructorOwner);
		WriteLabeled(builder, "  destructor-owner", body.DestructorOwner);
		WriteLabeled(builder, "  delegation", body.Delegation);
		WriteLabeled(builder, "  specialization", body.Specialization);

		builder.Append("  locals [").Append(body.Locals.Length).AppendLine("]");

		for (var index = 0; index < body.Locals.Length; index++)
		{
			builder.Append("    ");
			WriteValue(builder, body.Locals[index], []);
			builder.AppendLine();
		}

		builder.Append("  storage-shapes [").Append(body.StorageShapes.Count).AppendLine("]");

		foreach (var pair in body.StorageShapes.OrderBy(pair => pair.Key.ToDebugString(), StringComparer.Ordinal))
		{
			builder.Append("    ").Append(pair.Key.ToDebugString()).Append(" = ");
			WriteValue(builder, pair.Value, []);
			builder.AppendLine();
		}

		builder.Append("  globals [").Append(body.GlobalStorage.Count).AppendLine("]");

		foreach (var pair in body.GlobalStorage.OrderBy(pair => pair.Key.ToDebugString(), StringComparer.Ordinal))
		{
			builder.Append("    ").Append(pair.Key.ToDebugString()).Append(" = ");
			WriteValue(builder, pair.Value, []);
			builder.AppendLine();
		}

		WriteLabeled(builder, "  root", body.Root);
		WriteLabeled(builder, "  scope-tree", body.ScopeTree);
		WriteLabeled(builder, "  source-map", body.SourceMap);
		WriteLabeled(builder, "  generated-body-requests", body.GeneratedBodyRequests);
		WriteLabeled(builder, "  diagnostic-references", body.DiagnosticReferences);
		builder.Append("  operations [").Append(body.Operations.Length).AppendLine("]");

		for (var index = 0; index < body.Operations.Length; index++)
		{
			builder.Append("    ");
			WriteValue(builder, body.Operations[index], []);
			builder.AppendLine();
		}
	}

	/// <summary>
	/// Writes one named value when the value is present.
	/// </summary>
	private static void WriteLabeled(StringBuilder builder, string label, object? value)
	{
		if (value is null)
			return;

		builder.Append(label).Append(' ');
		WriteValue(builder, value, []);
		builder.AppendLine();
	}

	/// <summary>
	/// Writes a reflection-independent representation of one inspection value,
	/// guarding recursive object graphs with the active reference set.
	/// </summary>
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

			case HirDeclarationEnvironment environment:
				builder.Append("declaration-environment(").Append(JsonSerializer.Serialize(environment.FilePath)).Append(',')
					.Append(JsonSerializer.Serialize(environment.Namespace)).Append(',')
					.Append(environment.Substitution.Key).Append(')');

				return;

			case GenericSubstitutionIdentity substitution:
				builder.Append("substitution(").Append(substitution.Key).Append(')');

				return;

			case HirScopeId scopeId:
				builder.Append('S').Append(scopeId.Ordinal);

				return;

			case HirSourceOriginId sourceOriginId:
				builder.Append('O').Append(sourceOriginId.Ordinal);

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

			case IEnumerable sequence:
				builder.Append('[');
				var first = true;

				foreach (var element in sequence)
				{
					if (!first)
					{
						builder.Append(',');
					}

					first = false;
					WriteValue(builder, element, active);
				}

				builder.Append(']');

				return;
		}

		var type = value.GetType();
		var added = active.Add(value);
		if (!added)
		{
			builder.Append("<cycle>");

			return;
		}

		try
		{
			builder.Append(type.Name).Append('{');
			var properties = type.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
				.Where(IsInspectableProperty)
				.OrderBy(property => property.Name, StringComparer.Ordinal)
				.ToArray();

			for (var index = 0; index < properties.Length; index++)
			{
				if (index != 0)
				{
					builder.Append(';');
				}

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

	/// <summary>
	/// Checks whether a reflected property can be included in a structural dump.
	/// </summary>
	private static bool IsInspectableProperty(PropertyInfo property)
	{
		if (property.GetIndexParameters().Length != 0)
		{
			return false;
		}

		if (property.Name == "EqualityContract")
		{
			return false;
		}

		return property.GetMethod is not null;
	}

	/// <summary>
	/// Formats an origin chain while guarding recursive chains with a fresh active set.
	/// </summary>
	private static string FormatOrigin(HirOrigin origin)
	{
		return FormatOrigin(origin, new HashSet<HirOrigin>(ReferenceEqualityComparer.Instance));
	}

	/// <summary>
	/// Formats one origin chain node and its trigger or related origins.
	/// </summary>
	private static string FormatOrigin(HirOrigin origin, HashSet<HirOrigin> active)
	{
		var added = active.Add(origin);
		if (!added)
		{
			return "<cycle>";
		}

		try
		{
			var span = origin.Span;
			var prefix = $"origin({JsonSerializer.Serialize(origin.FilePath)}:{span.Start}+{span.Length}";

			switch (origin)
			{
				case HirWrittenOrigin:
					return prefix + ")";

				case HirGeneratedOrigin generated:
					return prefix + $",generated={generated.Purpose}/{generated.Role},trigger={FormatOrigin(generated.TriggerOrigin, active)})";

				case HirInstantiatedOrigin instantiated:
					return prefix
						+ $",instantiated={JsonSerializer.Serialize(instantiated.InstanceKey.ToDebugString())}"
						+ $",definition={FormatOrigin(instantiated.Definition, active)}"
						+ (instantiated.DemandOrigin is { } demand ? $",demand={FormatOrigin(demand, active)}" : string.Empty)
						+ ")";

				case HirDefaultedOrigin defaulted:
					return prefix
						+ $",default={defaulted.ParameterOrdinal}"
						+ $",parameter={FormatOrigin(defaulted.ParameterOrigin, active)}"
						+ $",call={FormatOrigin(defaulted.CallOrigin, active)})";

				default:
					return prefix + ")";
			}
		}
		finally
		{
			active.Remove(origin);
		}
	}
}
