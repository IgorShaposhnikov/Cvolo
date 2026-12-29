using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Cvolo.Analysis.Effects;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Queries;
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
	private const string UnknownUnavailableMessage = "MIR unavailable kind=Unknown status=unavailable concrete=false verified=false origin=\"Unrecognized lowering result.\"";
	private const string InvalidGraphUnavailableMessage = "MIR unavailable kind=InvalidGraph status=unavailable concrete=false verified=false reason=\"Graph has no sealed verified ownership and effect facts.\"";

	/// <summary>
	/// Retained immutable evidence for one exact verified MIR graph. Graph,
	/// cleanup, ownership and effect revisions are derived only from this
	/// graph's semantic content so equivalent rebuilds print identically.
	/// </summary>
	internal sealed record MirDumpEvidence(MirBodyInstanceId Instance, MirEnvironmentId Environment, string GraphRevision,
		string CleanupRevision, string OwnershipRevision, string EffectRevision, string BodyContent, string CleanupContent,
		string OwnershipPolicy, string[] Outcomes);

	/// <summary>
	/// Writes the deterministic inspection dump for a lowering result,
	/// preserving explicit unavailable metadata instead of inventing a graph.
	/// </summary>
	internal static string Write(MirLoweringResult result, SourceOrigin? sourceOrigin = null, string? filePath = null, TextSpan? declarationSpan = null,
		MirCallEffects? effects = null, InspectionDumpIdentity? identity = null)
	{
		return result switch
		{
			MirLoweredBody lowered => Write(lowered.Body, sourceOrigin, filePath, declarationSpan, effects, identity),
			MirUnavailableBody unavailable => WriteUnavailable(unavailable, sourceOrigin, filePath, declarationSpan, identity),
			_ => UnknownUnavailableMessage + Environment.NewLine
		};
	}

	/// <summary>
	/// Writes the deterministic inspection dump for one verified body whose
	/// sealed graph evidence can be captured exactly.
	/// </summary>
	internal static string Write(MirBody body, SourceOrigin? sourceOrigin = null, string? filePath = null, TextSpan? declarationSpan = null,
		MirCallEffects? effects = null, InspectionDumpIdentity? identity = null)
	{
		if (TryCaptureEvidence(body, effects) is not { } evidence)
		{
			return InvalidGraphUnavailableMessage + Environment.NewLine;
		}

		var builder = new StringBuilder();
		builder.Append("MIR body ").Append(JsonSerializer.Serialize(body.Signature.DisplayName))
			.Append(" callable=").Append(body.Signature.Callable.ToDebugString())
			.Append(" status=verified concrete=true verified=true").AppendLine();
		builder.Append("  state=").Append(body.GraphState)
			.Append(" body-instance=body#").Append(evidence.Instance.Source.Ordinal)
			.Append(" environment=environment(").Append(evidence.Environment.Source.ResolutionKey).Append('|')
			.Append(evidence.Environment.Source.SubstitutionKey).Append(')')
			.Append(" graph-revision=").Append(evidence.GraphRevision).AppendLine();
		identity?.Write(builder);
		WriteSourceOrigin(builder, sourceOrigin, filePath, declarationSpan);
		builder.Append("  entry=B").Append(body.Entry.Ordinal).Append(" root=").Append(body.RootScope.Ordinal)
			.Append(" revision=").Append(evidence.GraphRevision).AppendLine();
		builder.Append("  ownership-policy=").Append(evidence.OwnershipPolicy)
			.Append(" ownership-revision=").Append(evidence.OwnershipRevision)
			.Append(" cleanup-revision=").Append(evidence.CleanupRevision).AppendLine();
		builder.Append("  effect-schema=").Append(EffectTrustEvidence.CurrentSchemaRevision.ToString(CultureInfo.InvariantCulture))
			.Append(" final-policy=").Append(MirFinalFactProducer.FinalPolicyRevision)
			.Append(" effect-revision=").Append(evidence.EffectRevision).AppendLine();
		builder.Append(evidence.BodyContent);
		builder.Append(evidence.CleanupContent);
		builder.Append("  outcomes [").Append(evidence.Outcomes.Length).AppendLine("]");

		foreach (var outcome in evidence.Outcomes)
		{
			builder.Append("    ").Append(outcome).AppendLine();
		}

		return builder.ToString();
	}

	/// <summary>
	/// Captures immutable dump evidence only when the body graph, cleanup
	/// receipt and ownership facts all agree on one verified revision.
	/// </summary>
	internal static MirDumpEvidence? TryCaptureEvidence(MirBody body, MirCallEffects? effects)
	{
		if (body.BodyInstanceId is not { } instance)
		{
			return null;
		}

		if (instance.Revision != body.Revision)
		{
			return null;
		}

		if (body.EnvironmentId is not { } environment)
		{
			return null;
		}

		if (body.GraphState != MirGraphState.Verified)
		{
			return null;
		}

		if (body.CleanupReceipt is not { } cleanup)
		{
			return null;
		}

		if (!ReferenceEquals(cleanup.ElaboratedRevision, body.Revision))
		{
			return null;
		}

		if (!Equals(cleanup.ElaboratedInstance, body.BodyInstanceId))
		{
			return null;
		}

		if (body.CleanupFacts is not { } cleanupFacts)
		{
			return null;
		}

		if (!cleanupFacts.Matches(body))
		{
			return null;
		}

		if (!MirCleanupPlanner.Validate(body, cleanupFacts, out _))
		{
			return null;
		}

		if (MirOwnershipFlowFacts.Capture(body, effects) is not { } flow)
		{
			return null;
		}

		if (!flow.Matches(body, MirOwnershipFlowFacts.SemanticPolicyRevision))
		{
			return null;
		}

		var bodyText = new StringBuilder();
		WriteBodyContent(bodyText, body);
		var graphRevision = VerifiedPublicationBoundary.Hash(bodyText.ToString());
		var cleanupText = new StringBuilder();
		WriteCleanupFacts(cleanupText, body, cleanupFacts);
		var cleanupRevision = VerifiedPublicationBoundary.Hash(cleanupText.ToString());
		var ownershipRevision = VerifiedPublicationBoundary.Hash(
			MirOwnershipFlowFacts.SemanticPolicyRevision + "|" + graphRevision + "|" + cleanupRevision + "|"
			+ string.Join(",", flow.DependencyVersions.Keys.OrderBy(key => key, StringComparer.Ordinal)));
		var outcomes = MirFinalFactProducer.FeasibleOutcomes(body)
			.OrderBy(outcome => outcome, StringComparer.Ordinal)
			.ToArray();
		var effectRevision = VerifiedPublicationBoundary.Hash(
			cleanupRevision + "|" + MirFinalFactProducer.FinalPolicyRevision + "|"
			+ EffectTrustEvidence.CurrentSchemaRevision.ToString(CultureInfo.InvariantCulture) + "|"
			+ string.Join(",", outcomes));

		return new MirDumpEvidence(instance, environment, graphRevision, cleanupRevision, ownershipRevision,
			effectRevision, bodyText.ToString(), cleanupText.ToString(), flow.PolicyRevision, outcomes);
	}

	/// <summary>
	/// Returns the deterministic canonical content digest of one graph.
	/// Process-local revision tokens, snapshot ordinals and object identities
	/// never enter the digest text.
	/// </summary>
	internal static string ComputeGraphDigest(MirBody body)
	{
		ArgumentNullException.ThrowIfNull(body);
		var text = new StringBuilder();
		WriteBodyContent(text, body);

		return VerifiedPublicationBoundary.Hash(text.ToString());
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

		foreach (var action in body.CleanupActions
			.OrderBy(action => action.Scope.Ordinal)
			.ThenBy(action => action.Entry.Ordinal))
		{
			builder.Append("    ");
			WriteValue(builder, action, []);
			builder.AppendLine();
		}
	}

	/// <summary>
	/// Renders canonical ownership obligations, allocations and ordered exit
	/// cleanup plans for one exact verified graph revision. The text is stable
	/// across processes and never includes object identity or map order.
	/// </summary>
	private static void WriteCleanupFacts(StringBuilder builder, MirBody body, MirCleanupFactSnapshot facts)
	{
		var owners = facts.Owners.Values
			.OrderBy(owner => owner.Id.Value, StringComparer.Ordinal)
			.ToArray();
		builder.Append("  obligations [").Append(owners.Length).AppendLine("]");

		foreach (var owner in owners)
		{
			var childCoverage = owner.ChildCoverage
				.OrderBy(child => child.Value, StringComparer.Ordinal)
				.Select(child => child.Value);
			builder.Append("    owner=").Append(owner.Id.Value)
				.Append(" local=").Append(owner.Local is { } local ? $"L{local.Ordinal}" : "none")
				.Append(" scope=R").Append(owner.Scope.Ordinal)
				.Append(" type=").Append(owner.Type.ToDebugString())
				.Append(" disposition=").Append(owner.Disposition)
				.Append(" conditional=").Append(owner.IsConditional ? "true" : "false")
				.Append(" unavailable=").Append(owner.MayBeUnavailable ? "true" : "false")
				.Append(" place=").Append(owner.Place is { } place ? $"P(B{place.Block.Ordinal},{place.Ordinal})" : "none")
				.Append(" reservation=").Append(owner.Reservation is { } reservation ? $"P(B{reservation.Block.Ordinal},{reservation.Ordinal})" : "none")
				.Append(" children=[")
				.Append(string.Join(",", childCoverage))
				.AppendLine("]");
		}

		var allocations = facts.Allocations.Values
			.OrderBy(allocation => allocation.Id.Value, StringComparer.Ordinal)
			.ToArray();
		builder.Append("  allocations [").Append(allocations.Length).AppendLine("]");

		foreach (var allocation in allocations)
		{
			builder.Append("    allocation=").Append(allocation.Id.Value)
				.Append(" owner=").Append(allocation.Owner.Value)
				.Append(" type=").Append(allocation.Type.ToDebugString())
				.Append(" provider=").Append(allocation.Provider)
				.Append(" allocator=").Append(allocation.AllocatorIdentity ?? "none")
				.Append(" bytes=").Append(allocation.ByteLength.ToString(CultureInfo.InvariantCulture))
				.Append(" elements=").Append(allocation.ElementCount.ToString(CultureInfo.InvariantCulture))
				.Append(" element-size=").Append(allocation.ElementSize.ToString(CultureInfo.InvariantCulture))
				.Append(" release-through-provider=").Append(allocation.RequiresProviderCall ? "true" : "false").AppendLine();
		}

		builder.Append("  cleanup-plans [").Append(facts.Plans.Count).AppendLine("]");
		var plans = facts.Plans.Values
			.OrderBy(plan => plan.Edge.Source.Ordinal)
			.ThenBy(plan => plan.Edge.Target?.Ordinal ?? -1)
			.ToArray();

		foreach (var plan in plans)
		{
			builder.Append("    exit(B").Append(plan.Edge.Source.Ordinal).Append("->")
				.Append(plan.Edge.Target is { } target ? $"B{target.Ordinal}" : "end")
				.Append(") continuation=")
				.Append(plan.Continuation is { } continuation ? $"B{continuation.Ordinal}" : "none")
				.Append(" actions=[").Append(plan.OrderedActions.Length).AppendLine("]");

			foreach (var action in plan.OrderedActions.OrderBy(action => action.Ordinal))
			{
				builder.Append("      ").Append(action.ActionId)
					.Append(':').Append(action.Kind)
					.Append('/').Append(action.Condition)
					.Append(" owner=").Append(action.Owner.Value)
					.Append(" disposition=").Append(action.RequiredDisposition)
					.Append(" reason=").Append(action.Reason)
					.Append(" local=").Append(action.Local is { } actionLocal ? $"L{actionLocal.Ordinal}" : "none")
					.Append(" allocation=").Append(action.Allocation?.Value ?? "none").AppendLine();
			}
		}
	}

	/// <summary>
	/// Records the exact source provenance supplied by the tooling snapshot
	/// when that caller has it; direct analysis dumps remain unchanged.
	/// </summary>
	internal static void WriteSourceOrigin(StringBuilder builder, SourceOrigin? sourceOrigin, string? filePath, TextSpan? declarationSpan)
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

	/// <summary>
	/// Writes explicit unavailable metadata for a lowering result that has
	/// no exact verified MIR body to render.
	/// </summary>
	private static string WriteUnavailable(MirUnavailableBody unavailable, SourceOrigin? sourceOrigin, string? filePath, TextSpan? declarationSpan,
		InspectionDumpIdentity? identity)
	{
		var recovery = unavailable.Kind is MirUnavailableKind.UnavailableHir or MirUnavailableKind.InvalidHir;
		var status = recovery ? "recovery" : "unavailable";
		var builder = new StringBuilder();
		builder.Append("MIR unavailable kind=").Append(unavailable.Kind)
			.Append(" status=").Append(status)
			.Append(" concrete=false verified=false")
			.Append(" origin=").Append(RenderValue(unavailable.Origin))
			.Append(" reason=").Append(JsonSerializer.Serialize(unavailable.Reason)).AppendLine();
		identity?.Write(builder);
		WriteSourceOrigin(builder, sourceOrigin, filePath, declarationSpan);

		return builder.ToString();
	}

	/// <summary>
	/// Renders one retained semantic value using the same deterministic
	/// ordering and symbolic identity rules as the MIR dump.
	/// </summary>
	internal static string RenderValue(object? value)
	{
		var builder = new StringBuilder();
		WriteValue(builder, value, []);

		return builder.ToString();
	}

	/// <summary>
	/// Renders one semantic value with deterministic collection ordering,
	/// symbolic identity formatting and cycle protection.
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
		var addedValue = active.Add(value);
		if (!addedValue)
		{
			builder.Append("<cycle>");

			return;
		}

		try
		{
			builder.Append(type.Name).Append('{');
			var properties = type.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
				.Where(IsDumpableProperty)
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
	/// Selects readable instance properties for reflection-based fallback
	/// value rendering, excluding indexers and record equality metadata.
	/// </summary>
	private static bool IsDumpableProperty(PropertyInfo property)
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
	/// Renders a dictionary key through the canonical value renderer so it
	/// sorts by the same symbolic text shown in the dump.
	/// </summary>
	private static string KeyText(object? key)
	{
		var builder = new StringBuilder();
		WriteValue(builder, key, []);

		return builder.ToString();
	}

	/// <summary>
	/// Renders one HIR origin with a fresh cycle-detection set.
	/// </summary>
	private static string FormatOrigin(HirOrigin origin)
	{
		return FormatOrigin(origin, new HashSet<HirOrigin>(ReferenceEqualityComparer.Instance));
	}

	/// <summary>
	/// Renders one HIR origin with deterministic nested origin formatting
	/// and cycle protection over shared origin identities.
	/// </summary>
	private static string FormatOrigin(HirOrigin origin, HashSet<HirOrigin> active)
	{
		var addedOrigin = active.Add(origin);
		if (!addedOrigin)
		{
			return "<cycle>";
		}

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
