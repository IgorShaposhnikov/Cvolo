using System.Globalization;
using System.Text;
using System.Text.Json;
using Cvolo.Analysis.Effects;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Queries;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Deterministic control-flow dump for one shared managed MIR publication.
/// Blocks, labeled edges, instructions, selected call contracts and cleanup
/// obligations are rendered from the exact sealed graph; unavailable or
/// recovery products stay explicitly non-verified and never fabricate a CFG.
/// </summary>
internal static class MirControlFlowDump
{
	/// <summary>
	/// Writes the deterministic control-flow dump for a lowering result,
	/// preserving explicit unavailable or recovery states without a CFG.
	/// </summary>
	internal static string Write(MirLoweringResult? result, SourceOrigin? sourceOrigin = null, string? filePath = null,
		TextSpan? declarationSpan = null, MirCallEffects? effects = null, InspectionDumpIdentity? identity = null)
	{
		switch (result)
		{
			case null:
				return WriteUnavailable("Missing", "unavailable", "Missing MIR publication.", null, sourceOrigin, filePath, declarationSpan, identity);

			case MirLoweredBody lowered:
				return Write(lowered.Body, sourceOrigin, filePath, declarationSpan, effects, identity);

			case MirUnavailableBody unavailable:
				var recovery = unavailable.Kind is MirUnavailableKind.UnavailableHir or MirUnavailableKind.InvalidHir;
				var status = recovery ? "recovery" : "unavailable";

				return WriteUnavailable(unavailable.Kind.ToString(), status, unavailable.Reason, unavailable.Origin,
					sourceOrigin, filePath, declarationSpan, identity);

			default:
				return WriteUnavailable("Unknown", "unavailable", "Unrecognized lowering result.", null,
					sourceOrigin, filePath, declarationSpan, identity);
		}
	}

	/// <summary>
	/// Writes the deterministic control-flow dump for one verified body
	/// whose sealed graph evidence can be captured exactly.
	/// </summary>
	internal static string Write(MirBody body, SourceOrigin? sourceOrigin = null, string? filePath = null,
		TextSpan? declarationSpan = null, MirCallEffects? effects = null, InspectionDumpIdentity? identity = null)
	{
		if (MirDump.TryCaptureEvidence(body, effects) is not { } evidence)
		{
			var invalidGraphReason = "Graph has no sealed verified ownership and effect facts.";

			return WriteUnavailable("InvalidGraph", "unavailable", invalidGraphReason,
				null, sourceOrigin, filePath, declarationSpan, identity);
		}

		var builder = new StringBuilder();
		builder.Append("CFG body ").Append(JsonSerializer.Serialize(body.Signature.DisplayName))
			.Append(" callable=").Append(body.Signature.Callable.ToDebugString())
			.Append(" status=verified concrete=true verified=true").AppendLine();
		identity?.Write(builder);
		builder.Append("  state=").Append(body.GraphState)
			.Append(" body-instance=body#").Append(evidence.Instance.Source.Ordinal)
			.Append(" environment=environment(").Append(evidence.Environment.Source.ResolutionKey).Append('|')
			.Append(evidence.Environment.Source.SubstitutionKey).Append(')')
			.Append(" graph-revision=").Append(evidence.GraphRevision).AppendLine();
		MirDump.WriteSourceOrigin(builder, sourceOrigin, filePath, declarationSpan);
		builder.Append("  entry=B").Append(body.Entry.Ordinal)
			.Append(" root=R").Append(body.RootScope.Ordinal)
			.Append(" blocks=").Append(body.Blocks.Length.ToString(CultureInfo.InvariantCulture))
			.Append(" revision=").Append(evidence.GraphRevision).AppendLine();
		builder.Append("  ownership-policy=").Append(evidence.OwnershipPolicy)
			.Append(" ownership-revision=").Append(evidence.OwnershipRevision)
			.Append(" cleanup-revision=").Append(evidence.CleanupRevision).AppendLine();
		builder.Append("  effect-schema=").Append(EffectTrustEvidence.CurrentSchemaRevision.ToString(CultureInfo.InvariantCulture))
			.Append(" final-policy=").Append(MirFinalFactProducer.FinalPolicyRevision)
			.Append(" effect-revision=").Append(evidence.EffectRevision).AppendLine();
		builder.Append("  signature=").Append(MirDump.RenderValue(body.Signature)).AppendLine();
		builder.Append("  native-integer-bits=").Append(body.NativeIntegerBits.ToString(CultureInfo.InvariantCulture)).AppendLine();

		WriteBlocks(builder, body);
		WriteCalls(builder, body);
		builder.Append("  scopes [").Append(body.Scopes.Length.ToString(CultureInfo.InvariantCulture)).AppendLine("]");

		foreach (var scope in body.Scopes.OrderBy(scope => scope.Id.Ordinal))
		{
			builder.Append("    ").Append(MirDump.RenderValue(scope)).AppendLine();
		}

		builder.Append("  locals [").Append(body.Locals.Length.ToString(CultureInfo.InvariantCulture)).AppendLine("]");

		foreach (var local in body.Locals)
		{
			builder.Append("    ").Append(MirDump.RenderValue(local)).AppendLine();
		}

		builder.Append("  storage-shapes [").Append(body.StorageShapes.Count.ToString(CultureInfo.InvariantCulture)).AppendLine("]");

		foreach (var pair in body.StorageShapes.OrderBy(pair => pair.Key.ToDebugString(), StringComparer.Ordinal))
		{
			builder.Append("    ").Append(pair.Key.ToDebugString()).Append(" = ")
				.Append(MirDump.RenderValue(pair.Value)).AppendLine();
		}

		builder.Append(evidence.CleanupContent);
		builder.Append("  cleanup-actions [").Append(body.CleanupActions.Length.ToString(CultureInfo.InvariantCulture)).AppendLine("]");

		foreach (var action in body.CleanupActions
			.OrderBy(action => action.Scope.Ordinal)
			.ThenBy(action => action.Entry.Ordinal))
		{
			builder.Append("    ").Append(MirDump.RenderValue(action)).AppendLine();
		}

		builder.Append("  exit-cleanup [").Append(body.ExitCleanup.Count.ToString(CultureInfo.InvariantCulture)).AppendLine("]");

		foreach (var pair in body.ExitCleanup
			.OrderBy(pair => pair.Key.Source.Ordinal)
			.ThenBy(pair => pair.Key.Target?.Ordinal ?? -1))
		{
			builder.Append("    exit(B").Append(pair.Key.Source.Ordinal).Append("->")
				.Append(pair.Key.Target is { } target ? $"B{target.Ordinal}" : "end")
				.Append(") ").Append(MirDump.RenderValue(pair.Value)).AppendLine();
		}

		builder.Append("  outcomes [").Append(evidence.Outcomes.Length.ToString(CultureInfo.InvariantCulture)).AppendLine("]");

		foreach (var outcome in evidence.Outcomes)
		{
			builder.Append("    ").Append(outcome).AppendLine();
		}

		return builder.ToString();
	}

	/// <summary>
	/// Writes ordered blocks with instruction ordinals, terminators and
	/// labeled outgoing edges.
	/// </summary>
	private static void WriteBlocks(StringBuilder builder, MirBody body)
	{
		builder.Append("  blocks [").Append(body.Blocks.Length.ToString(CultureInfo.InvariantCulture)).AppendLine("]");

		foreach (var block in body.Blocks.OrderBy(block => block.Id.Ordinal))
		{
			var edges = LabeledEdges(block.Terminator).ToArray();
			builder.Append("    block B").Append(block.Id.Ordinal)
				.Append(" scope=R").Append(block.Scope.Ordinal)
				.Append(" instructions=").Append(block.Instructions.Length.ToString(CultureInfo.InvariantCulture))
				.Append(" edges=").Append(edges.Length.ToString(CultureInfo.InvariantCulture));

			if (!string.IsNullOrWhiteSpace(block.DisplayName))
			{
				builder.Append(" label=").Append(JsonSerializer.Serialize(block.DisplayName));
			}

			builder.AppendLine();

			for (var ordinal = 0; ordinal < block.Instructions.Length; ordinal++)
			{
				builder.Append("      B").Append(block.Id.Ordinal).Append(':').Append(ordinal.ToString(CultureInfo.InvariantCulture))
					.Append(' ').Append(MirDump.RenderValue(block.Instructions[ordinal])).AppendLine();
			}

			builder.Append("      terminator ").Append(MirDump.RenderValue(block.Terminator)).AppendLine();
			builder.Append("      edges [").Append(edges.Length.ToString(CultureInfo.InvariantCulture)).AppendLine("]");

			foreach (var (label, edge) in edges)
			{
				builder.Append("        edge ").Append(JsonSerializer.Serialize(label))
					.Append(" target=B").Append(edge.Target.Ordinal)
					.Append(' ').Append(MirDump.RenderValue(edge)).AppendLine();
			}
		}
	}

	/// <summary>
	/// Writes ordered call sites with their resolved selections and
	/// rendered operand values.
	/// </summary>
	private static void WriteCalls(StringBuilder builder, MirBody body)
	{
		var calls = new List<(string Site, string Callable, int Written, int Effective, int Defaults, HirSignature Signature, string Operands)>();

		foreach (var block in body.Blocks.OrderBy(block => block.Id.Ordinal))
		{
			for (var ordinal = 0; ordinal < block.Instructions.Length; ordinal++)
			{
				var instruction = block.Instructions[ordinal];
				var site = $"B{block.Id.Ordinal}:{ordinal.ToString(CultureInfo.InvariantCulture)}";

				switch (instruction)
				{
					case MirInvoke call:
						calls.Add(CallSummary(site, call.Selection, MirDump.RenderValue(call.Arguments)));

						break;

					case MirConstruct call:
						calls.Add(CallSummary(site, call.Selection, MirDump.RenderValue(call.Arguments)));

						break;

					case MirBeginConstructorReplacement call:
						calls.Add(CallSummary(site, call.Selection, MirDump.RenderValue(call.Arguments)));

						break;

					case MirConstructInto call:
						calls.Add(CallSummary(site, call.Selection, MirDump.RenderValue(call.Arguments)));

						break;

					case MirNativeInvoke call:
						calls.Add(CallSummary(site, call.Selection, MirDump.RenderValue(call.Arguments)));

						break;

					case MirDelegateInvoke call:
						calls.Add(CallSummary(site, call.Selection, MirDump.RenderValue(call.Arguments)));

						break;

					case MirIntrinsic call:
						calls.Add(CallSummary(site, call.Selection, MirDump.RenderValue(call.Arguments)));

						break;

					case MirOptionalInvoke call:
						calls.Add((site, call.Signature.Callable.ToDebugString(), call.Arguments.Length,
							call.Arguments.Length, 0, call.Signature, MirDump.RenderValue(call.Arguments)));

						break;
				}
			}
		}

		builder.Append("  calls [").Append(calls.Count.ToString(CultureInfo.InvariantCulture)).AppendLine("]");

		foreach (var call in calls)
		{
			builder.Append("    site=").Append(call.Site)
				.Append(" callable=").Append(call.Callable)
				.Append(" written-arguments=").Append(call.Written.ToString(CultureInfo.InvariantCulture))
				.Append(" effective-arguments=").Append(call.Effective.ToString(CultureInfo.InvariantCulture))
				.Append(" defaults=").Append(call.Defaults.ToString(CultureInfo.InvariantCulture))
				.Append(" operands=").Append(call.Operands).AppendLine();
			builder.Append("      signature=").Append(MirDump.RenderValue(call.Signature)).AppendLine();
		}
	}

	/// <summary>
	/// Summarizes one call selection into the row shape rendered by the
	/// control-flow call table.
	/// </summary>
	private static (string Site, string Callable, int Written, int Effective, int Defaults, HirSignature Signature, string Operands) CallSummary(
		string site, HirCallSelection selection, string operandText)
	{
		var defaults = selection.Arguments.Count(argument => argument.Default is not null);

		return (
			site,
			selection.Signature.Callable.ToDebugString(),
			selection.WrittenArgumentCount,
			selection.Arguments.Length,
			defaults,
			selection.Signature,
			operandText);
	}

	/// <summary>
	/// Enumerates the labeled outgoing edges of a terminator in stable
	/// rendering order, including cleanup and switch arms when present.
	/// </summary>
	private static IEnumerable<(string Label, MirEdge Edge)> LabeledEdges(MirTerminator terminator)
	{
		switch (terminator)
		{
			case MirGoto jump:
				yield return ("goto", jump.Edge);

				break;

			case MirBranch branch:
				yield return ("true", branch.WhenTrue);
				yield return ("false", branch.WhenFalse);

				break;

			case MirResultBranch result:
				yield return ("ok", result.Ok);
				yield return ("err", result.Err);

				break;

			case MirEnterCleanup cleanup:
				yield return ("entry", cleanup.Entry);

				break;

			case MirDeferPending pending:
				yield return ("pending", pending.Pending);
				yield return ("empty", pending.Empty);

				break;

			case MirDeferDispatch dispatch when !dispatch.Arms.IsDefault:
				foreach (var arm in dispatch.Arms)
				{
					yield return ($"arm[R{arm.Action.Ordinal}]", arm.Edge);
				}

				yield return ("empty", dispatch.Empty);

				break;

			case MirResumeCleanup resume when !resume.Routes.IsDefault:
				foreach (var route in resume.Routes)
				{
					yield return ($"route[B{route.Invocation.Ordinal}]", route.Continuation);
				}

				break;

			case MirBoundsBranch bounds:
				yield return ("valid", bounds.Valid);
				yield return ("invalid", bounds.Invalid);

				break;

			case MirLiveBranch live:
				yield return ("live", live.Live);
				yield return ("unavailable", live.Unavailable);

				break;

			case MirIndexConflictBranch conflict:
				yield return ("disjoint", conflict.Disjoint);
				yield return ("conflict", conflict.Conflict);

				break;

			case MirIntegerBranch integer:
				yield return ("valid", integer.Valid);
				yield return ("invalid", integer.Invalid);

				break;

			case MirFloatCastBranch cast:
				yield return ("valid", cast.Valid);
				yield return ("invalid", cast.Invalid);

				break;

			case MirSliceBoundsBranch sliceBounds:
				yield return ("valid", sliceBounds.Valid);
				yield return ("invalid", sliceBounds.Invalid);

				break;

			case MirSliceIterationBranch sliceIteration:
				yield return ("in-range", sliceIteration.InRange);
				yield return ("exhausted", sliceIteration.Exhausted);

				break;

			case MirArrayIterationBranch arrayIteration:
				yield return ("in-range", arrayIteration.InRange);
				yield return ("exhausted", arrayIteration.Exhausted);

				break;

			case MirSwitch dispatch:
				if (!dispatch.Cases.IsDefault)
				{
					foreach (var arm in dispatch.Cases)
					{
						yield return ($"case[{arm.VariantOrdinal.ToString(CultureInfo.InvariantCulture)}]", arm.Edge);
					}
				}

				yield return ("otherwise", dispatch.Otherwise);

				break;

			case MirOptionBranch optional:
				yield return ("some", optional.Some);
				yield return ("none", optional.None);

				break;
		}
	}

	/// <summary>
	/// Writes explicit unavailable control-flow metadata for a missing,
	/// invalid or unrecognized lowering result.
	/// </summary>
	private static string WriteUnavailable(string kind, string status, string reason, HirOrigin? origin,
		SourceOrigin? sourceOrigin, string? filePath, TextSpan? declarationSpan, InspectionDumpIdentity? identity)
	{
		var builder = new StringBuilder();
		builder.Append("CFG unavailable kind=").Append(kind)
			.Append(" status=").Append(status)
			.Append(" concrete=false verified=false")
			.Append(" origin=").Append(origin is null ? "none" : MirDump.RenderValue(origin))
			.Append(" reason=").Append(JsonSerializer.Serialize(reason)).AppendLine();
		identity?.Write(builder);
		MirDump.WriteSourceOrigin(builder, sourceOrigin, filePath, declarationSpan);

		return builder.ToString();
	}
}
