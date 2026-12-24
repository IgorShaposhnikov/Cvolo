using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Owns lowering dispatch, graph construction and sealing for one selected
/// normalized HIR body. Fragments are emitted through the typed MIR builder.
/// </summary>
internal sealed partial class BodyLowerer
{
	private sealed class UnsupportedOperation(HirOrigin origin, string reason) : Exception(reason)
	{
		internal HirOrigin Origin { get; } = origin;
	}

	private readonly HirBody _source;
	private readonly MirBuilder _builder;
	private readonly Func<HirBody, MirLoweringResult>? _lowerGenerated;
	private readonly List<ExitFrame> _exitFrames = [];
	private readonly Dictionary<HirRegionId, JumpTarget> _jumpTargets = [];
	private readonly Dictionary<HirOperationId, MirValueId> _capturedLoans = [];
	private readonly Dictionary<HirLocalId, MirPlaceId> _heapReservations = [];
	private int _cleanupDepth;
	private HirDefer? _activeDefer;
	private readonly Dictionary<HirRegionId, List<(HirDefer Defer, bool Variable)>> _dynamicDefers = [];
	private readonly Dictionary<HirOperationId, CleanupAction> _dynamicActions = [];

	private sealed class CleanupAction(HirRegion region, HirRegionId owner, MirCleanupAction plan)
	{
		internal HirRegion Region { get; } = region;
		internal HirRegionId Owner { get; } = owner;
		internal MirCleanupAction Plan { get; } = plan;
		internal List<(MirBlockId Invocation, MirBlockId Continuation)> Routes { get; } = [];
		internal bool Prepared { get; set; }
		internal MirBlockId? Resume { get; set; }
	}

	private sealed class ExitFrame(HirRegionId scope)
	{
		internal HirRegionId Scope { get; } = scope;
		internal List<CleanupAction> Actions { get; } = [];
	}

	/// <summary>
	/// The frame depth is captured before entering the target body. Break
	/// and continue discharge exactly the frames crossed by that transfer.
	/// A block that has no incoming transfer is never materialized.
	/// </summary>
	private sealed class JumpTarget(int frameDepth, HirRegionId breakScope, HirRegionId? continueScope)
	{
		internal int FrameDepth { get; } = frameDepth;
		internal HirRegionId BreakScope { get; } = breakScope;
		internal HirRegionId? ContinueScope { get; } = continueScope;
		internal MirBlockId? Break { get; set; }
		internal MirBlockId? Continue { get; set; }
	}

	private sealed record TryFrame(IReadOnlyDictionary<TypeIdentity, MirBlockId> Dispatch);

	private BodyLowerer(HirBody source, Func<HirBody, MirLoweringResult>? lowerGenerated = null)
	{
		_source = source;
		_lowerGenerated = lowerGenerated;
		_builder = new MirBuilder(source);
		SelectDynamicDefers(source.Root, []);
		var actionCounts = source.Operations.OfType<HirDefer>().GroupBy(action => action.Scope)
			.ToDictionary(group => group.Key, group => group.Count());
		foreach (var (owner, candidates) in _dynamicDefers.ToArray())
		{
			// All registrations of an owner must share the same ordered
			// activation representation; unsupported capture transport
			// cannot silently split the group.
			if (candidates.Count != actionCounts[owner] || !candidates.Any(candidate => candidate.Variable))
			{
				_dynamicDefers.Remove(owner);
			}
		}
	}

	/// <summary>
	/// The independent producer uses no inferred effects. Consumers may
	/// supply evidence from the exact checked HIR publication; symbolic
	/// cleanup selection and final elaborated verification then use the
	/// same evidence. Stale or unrelated input retains opaque barriers.
	/// </summary>
	internal static MirLoweringResult Lower(HirBodyResult input, MirCallEffects? effects = null,
		Dictionary<MirExitSite, ImmutableArray<MirBackingDisposition>>? backingDispositions = null,
		Func<HirBody, MirLoweringResult>? lowerGenerated = null,
		IMirOwnershipEffectFactsSupplier? effectFactsSupplier = null)
	{
		if (input is HirUnavailableBody unavailable)
			return new MirUnavailableBody(MirUnavailableKind.UnavailableHir, unavailable.Origin, unavailable.Kind.ToString(), unavailable);

		if (input is not HirConcreteBody concrete)
			throw new ArgumentException("Unknown HIR result.", nameof(input));

		var body = concrete.Body;
		if (effects is not null && !effects.AppliesTo(body))
			effects = null;

		if (!HirVerifier.TryValidate(body, inferBackingTransfers: false, out var failure))
			return new MirUnavailableBody(MirUnavailableKind.InvalidHir, body.Root.Origin, failure?.ToString() ?? "Invalid concrete HIR.");

		if (!MirTypeContracts.SupportsSignature(body.Signature, body.StorageShapes)
			|| body.Locals.Any(local => !MirTypeContracts.SupportsValue(local.Type, body.StorageShapes)))
		{
			return new MirUnavailableBody(MirUnavailableKind.UnsupportedOperation, body.Root.Origin, "Unsupported storage or callable contract.");
		}

		try
		{
			var graph = new BodyLowerer(body, lowerGenerated).Build();
			if (!MirSemanticVerifier.TryVerifySymbolic(graph, out var exitCleanup, effects: effects))
				return new MirUnavailableBody(MirUnavailableKind.InvalidGraph, body.Root.Origin, "Lowered graph failed structural verification.");

			graph = graph with { ExitCleanup = exitCleanup, DropRecipes = MirDropRecipes.Create(graph, effects), GraphState = MirGraphState.StructurallyValid };
			graph = new MirCleanupElaboration(graph, effects).Elaborate();
			graph = graph with { GraphState = MirGraphState.Verified };

			if (!MirSemanticVerifier.IsValid(graph, effects, backingDispositions))
				return new MirUnavailableBody(MirUnavailableKind.InvalidGraph, body.Root.Origin, "Elaborated graph failed structural verification.");

			graph = graph with { CleanupFacts = MirCleanupPlanner.Build(graph, effects: effects) };
			if (!MirCleanupPlanner.Validate(graph, graph.CleanupFacts, out var cleanupFailure))
				return new MirUnavailableBody(MirUnavailableKind.InvalidGraph, body.Root.Origin,
					"Elaborated graph failed ownership obligation planning: " + cleanupFailure);

			if (effectFactsSupplier is not null
				&& !MirEffectRevisionBoundary.TrySupplyReceipt(effectFactsSupplier, graph, effects, out _))
				return new MirUnavailableBody(MirUnavailableKind.InvalidGraph, body.Root.Origin, "Final ownership and effect revision receipt was rejected.");

			return new MirLoweredBody(graph);
		}
		catch (UnsupportedOperation error)
		{
			return new MirUnavailableBody(MirUnavailableKind.UnsupportedOperation, error.Origin, error.Message);
		}
	}

	/// <summary>
	/// Infers finite reference and descriptor transfers from an unpublished typed body.
	/// No source selection is supplied. The converged reservations become
	/// ordinary checked HIR claims only after a second, strict lowering.
	/// While, for and nonowning foreach use the ordinary fixed point.
	/// Structural iteration requires closed receiver effects. Scalar defer captures
	/// use the existing cleanup continuations, including counted and stacked
	/// drains and checked scalar Result exits through finally. Independent
	/// resource snapshots, including logical array and field state and
	/// active tagged payloads, may move through the existing defer stack.
	/// Reference-bearing captures and opaque calls remain excluded.
	/// </summary>
	internal static (HirBody Source, MirBody Graph)? InferBackingTransfers(MirLegacyInferenceOptIn optIn, HirBody source, MirCallEffects? effects = null)
	{
		return InferBackingTransfers(optIn, source, out _, effects);
	}

	/// <summary>
	/// Reports the failing verification boundary without publishing a
	/// provisional graph or a partial backing selection.
	/// </summary>
	internal static (HirBody Source, MirBody Graph)? InferBackingTransfers(MirLegacyInferenceOptIn optIn, HirBody source, out string? failure, MirCallEffects? effects = null)
	{
		RequireLegacyInference(optIn);
		return InferVerifiedBackingTransfers(source, out failure, effects);
	}

	/// <summary>
	/// Verified production path for selecting backing transfers. The
	/// provisional source is never published; only strict verified lowering
	/// of the converged checked HIR is returned.
	/// </summary>
	internal static (HirBody Source, MirBody Graph)? InferVerifiedBackingTransfers(HirBody source, out string? failure, MirCallEffects? effects = null)
	{
		failure = null;
		if (source.AllowsUnsafe || source.ConstructorOwner is not null || source.DestructorOwner is not null || source.NativeExport is not null
			|| !source.Locals.Any(local => local.IsHeapAllocated)
			|| !HirVerifier.IsValid(source, inferBackingTransfers: true)
			|| !SupportsBackingInferenceCleanup(source)
			|| !HirVerifier.IsBackingInferenceStorage(source, source.Signature.ReturnType))
		{
			failure = "Provisional HIR failed the backing inference contract.";
			return null;
		}

		try
		{
			var graph = new BodyLowerer(source).Build();
			var selected = new Dictionary<MirBlockId, ImmutableArray<MirPlaceId>>();
			var callerEffects = effects?.ForBackingInferenceCaller(source);
			if (!MirSemanticVerifier.TryVerifySymbolic(graph, out _, effects: callerEffects, inferredTransfers: selected))
			{
				failure = "Provisional MIR failed symbolic backing verification.";
				return null;
			}

			var returns = new Dictionary<HirOperationId, ImmutableArray<HirLocalId>>();
			foreach (var block in graph.Blocks.Where(block => block.Terminator is MirReturn))
			{
				var returned = (MirReturn)block.Terminator;
				if (returned.SourceReturn is not { } site || !selected.TryGetValue(block.Id, out var reservations)
					|| !returns.TryAdd(site, reservations.Select(reservation =>
						((MirHeapReserve)graph.Blocks[reservation.Block.Ordinal].Instructions[reservation.Ordinal]).Local).ToImmutableArray()))
				{
					failure = "An inferred terminal backing set has no unique source return.";
					return null;
				}
			}

			var sourceReturns = source.Operations.OfType<HirReturn>().ToArray();
			if (returns.Count != sourceReturns.Length || sourceReturns.Any(returned => !returns.ContainsKey(returned.Id)))
			{
				failure = "Not every source return has a verified terminal backing set.";
				return null;
			}

			var checkedSource = source with
			{
				Operations = [.. source.Operations.Select(operation => operation is HirReturn returned
					? returned with { TransferredBackings = returns[returned.Id] } : operation)]
			};
			var checkedEffects = effects?.ForBackingInferenceCaller(checkedSource);
			var result = Lower(new HirConcreteBody(checkedSource), checkedEffects);
			if (result is MirLoweredBody lowered)
				return (checkedSource, lowered.Body);

			failure = result is MirUnavailableBody unavailable ? unavailable.Reason : "Strict backing lowering failed.";
			return null;
		}
		catch (UnsupportedOperation error)
		{
			failure = error.Message;
			return null;
		}
	}

	/// <summary>
	/// Computes only independently releasable private owners from the
	/// provisional source. The graph and its scratch return origins are
	/// not published; full lowering still requires all transfer proofs.
	/// Array and slice iteration use checked induction and lexical exits.
	/// Structural iteration uses the closed receiver call-effect contract.
	/// </summary>
	internal static (MirBody Graph, ImmutableDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>> Releases)? InferPrivateBackingReleases(MirLegacyInferenceOptIn optIn, HirBody source, MirCallEffects? effects)
	{
		return InferPrivateBackingReleases(optIn, source, effects, out _);
	}

	/// <summary>
	/// Reports the rejected proof stage for independent regression
	/// diagnostics. The failure text confers no release authority;
	/// callers still require the same successful verified graph.
	/// </summary>
	internal static (MirBody Graph, ImmutableDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>> Releases)? InferPrivateBackingReleases(MirLegacyInferenceOptIn optIn, HirBody source, MirCallEffects? effects, out string? failure)
	{
		return InferPrivateBackingReleases(optIn, source, effects, out failure, out _);
	}

	/// <summary>
	/// Returns reservation-level dispositions from the same successful
	/// activation proof. Unresolved owners carry no release authority.
	/// Failed queries and graphs without active exiting reservations
	/// publish no evidence. An empty release set may still have unresolved owners.
	/// </summary>
	internal static (MirBody Graph, ImmutableDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>> Releases)? InferPrivateBackingReleases(
		MirLegacyInferenceOptIn optIn, HirBody source, MirCallEffects? effects, out string? failure,
		out ImmutableDictionary<MirExitSite, ImmutableArray<MirBackingDisposition>> dispositions)
	{
		RequireLegacyInference(optIn);
		return InferVerifiedPrivateBackingReleases(source, effects, out failure, out dispositions);
	}

	/// <summary>
	/// Verified production path for private backing-release evidence from
	/// the independent private backing proof. No legacy opt-in token is
	/// consulted; only verified exit programs and receipts are returned.
	/// </summary>
	internal static (MirBody Graph, ImmutableDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>> Releases)? InferVerifiedPrivateBackingReleases(
		HirBody source, MirCallEffects? effects, out string? failure,
		out ImmutableDictionary<MirExitSite, ImmutableArray<MirBackingDisposition>> dispositions)
	{
		dispositions = ImmutableDictionary<MirExitSite, ImmutableArray<MirBackingDisposition>>.Empty;
		failure = null;
		if (effects is null)
		{
			failure = "Private backing inference requires call-effect evidence.";
			return null;
		}

		if (!HirVerifier.IsValid(source, inferBackingTransfers: true))
		{
			failure = "Provisional HIR failed private backing structural verification.";
			return null;
		}

		if (!SupportsBackingInferenceCleanup(source) || !HirVerifier.IsBackingInferenceStorage(source, source.Signature.ReturnType))
		{
			failure = "Provisional HIR is outside the private backing cleanup or return storage contract.";
			return null;
		}

		try
		{
			var graph = new BodyLowerer(source).Build();
			var checkedDispositions = new Dictionary<MirExitSite, ImmutableArray<MirBackingDisposition>>();
			if (!MirSemanticVerifier.TryVerifyPrivateBackingReleases(graph, effects.ForBackingInferenceCaller(source), out var releases, checkedDispositions))
			{
				failure = "Provisional MIR failed independent private backing verification.";
				return null;
			}

			if (!MirBackingReceipts.MatchesPrivate(graph, releases, checkedDispositions))
			{
				failure = "Private backing receipts do not match the checked exit program.";
				return null;
			}

			if (!checkedDispositions.Values.Any(owners => !owners.IsEmpty))
			{
				failure = "Verified private backing graph has no active exiting backing.";
				return null;
			}

			dispositions = checkedDispositions.ToImmutableDictionary();
			return (graph, releases);
		}
		catch (UnsupportedOperation exception)
		{
			failure = exception.Message;
			return null;
		}
	}

	/// <summary>
	/// Rejects the compatibility inference entry unless the caller presents
	/// the explicit legacy route token. This keeps provisional selection from
	/// being reached as an implicit source of semantic authority.
	/// </summary>
	private static void RequireLegacyInference(MirLegacyInferenceOptIn optIn)
	{
		if (!optIn.IsExplicit)
			throw new InvalidOperationException("Provisional backing inference requires the explicit legacy compatibility opt-in.");
	}

	/// <summary>
	/// Both transfer and release-only inference require an independently
	/// checked scalar-field iterator owner. The MIR verifier checks its
	/// actual destruction and invocation contracts.
	/// </summary>
	private static bool SupportsBackingInferenceCleanup(HirBody source)
	{
		return !source.Operations.Any(operation => operation is HirForeach { RequiresIteratorCleanup: true } loop
			&& (loop.Iterator is not { } iterator
				|| source.StorageShapes.GetValueOrDefault(source.Locals[iterator.Ordinal].Type) is not HirStructShape { Destructor: not null } shape
				|| !shape.Fields.All(field => ScalarPrimitiveFacts.IsScalar(field.Type)))
			|| operation is HirDefer defer && defer.Captures.Any(capture =>
				!ScalarPrimitiveFacts.IsScalar(source.Locals[capture.Ordinal].Type)
				&& (source.Locals[capture.Ordinal].IsHeapAllocated
					|| !defer.OwnerCaptures.Any(transfer => transfer.Source == capture)
					|| !HirDeferOwnerCapture.SupportsTransport(source.Locals[capture.Ordinal].Type, source.StorageShapes))));
	}

	/// <summary>
	/// Collects actions with supported capture transport by lexical owner before
	/// lowering any exit. A sole variable site can use a count; multiple
	/// sites require one ordered stack, including unconditional sites.
	/// </summary>
	private void SelectDynamicDefers(HirRegion region, List<(HirRegionId Scope, bool Variable)> ancestors, bool variable = false)
	{
		ancestors.Add((region.Id, variable));
		foreach (var id in region.Statements)
		{
			switch (_source.GetOperation(id))
			{
				case HirDefer defer when defer.Captures.All(capture => ScalarPrimitiveFacts.IsScalar(_source.Locals[capture.Ordinal].Type)
					|| defer.OwnerCaptures.Any(transfer => transfer.Source == capture)):
					var owner = ancestors.FindIndex(frame => frame.Scope == defer.Scope);
					if (owner >= 0)
					{
						if (!_dynamicDefers.TryGetValue(defer.Scope, out var candidates))
						{
							candidates = [];
							_dynamicDefers.Add(defer.Scope, candidates);
						}

						candidates.Add((defer, ancestors.Skip(owner + 1).Any(frame => frame.Variable) || defer.Scope != region.Id && !defer.Captures.IsEmpty));
					}
					break;

				case HirBlock block:
					SelectDynamicDefers(block.Body, ancestors);
					break;

				case HirIf branch:
					SelectDynamicDefers(branch.Then, ancestors, true);
					if (branch.Else is { } alternative)
					{
						SelectDynamicDefers(alternative, ancestors, true);
					}

					break;

				case HirWhile loop:
					SelectDynamicDefers(loop.Body, ancestors, true);
					break;

				case HirFor loop:
					SelectDynamicDefers(loop.Body, ancestors, true);
					break;

				case HirForeach loop:
					SelectDynamicDefers(loop.Body, ancestors, true);
					break;

				case HirSwitch dispatch:
					foreach (var arm in dispatch.Arms)
					{
						SelectDynamicDefers(arm.Body, ancestors, true);
					}

					break;

				case HirCatchDiscard catcher:
					SelectDynamicDefers(catcher.Handler, ancestors, true);
					break;

				case HirTry attempt:
					SelectDynamicDefers(attempt.Body, ancestors, true);
					foreach (var handler in attempt.Catches)
					{
						SelectDynamicDefers(handler.Body, ancestors, true);
					}

					break;
			}
		}

		ancestors.RemoveAt(ancestors.Count - 1);
	}

	private MirBody Build()
	{
		_builder.BeginBody();
		_builder.EnterScope(_source.Root, null);
		var entry = _builder.CreateBlock(_source.Root.Id);
		_builder.SelectBlock(entry);
		LowerRegion(_source.Root);

		if (_builder.Current is not null)
		{
			if (!_source.Signature.ReturnType.Equals(TypeSymbol.Void.Identity))
				throw new UnsupportedOperation(_source.Root.Origin, "Non-void fallthrough.");

			_builder.Terminate(new MirReturn(_source.Root.Origin, null, _builder.ExitPath()));
		}

		return _builder.SealGraph(entry);
	}
}
