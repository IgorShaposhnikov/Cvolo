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
	/// <summary>
	/// Signals that the selected HIR body uses an operation outside the supported lowering slice.
	/// </summary>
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
	private readonly List<MirAllocationPlan> _allocationPlans = [];
	private int _cleanupDepth;
	private HirDefer? _activeDefer;
	private readonly Dictionary<HirRegionId, List<(HirDefer Defer, bool Variable)>> _dynamicDefers = [];
	private readonly Dictionary<HirOperationId, CleanupAction> _dynamicActions = [];

	/// <summary>
	/// Tracks one cleanup action graph, invocation routes and pending resume state for a lexical scope.
	/// </summary>
	private sealed class CleanupAction(HirRegion region, HirRegionId owner, MirCleanupAction plan)
	{
		internal HirRegion Region { get; } = region;
		internal HirRegionId Owner { get; } = owner;
		internal MirCleanupAction Plan { get; } = plan;
		internal List<(MirBlockId Invocation, MirBlockId Continuation)> Routes { get; } = [];
		internal bool Prepared { get; set; }
		internal MirBlockId? Resume { get; set; }
	}

	/// <summary>
	/// Groups the cleanup actions owned by one active lexical exit frame.
	/// </summary>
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

	/// <summary>
	/// Maps each checked error payload type in a try body to its dispatch block.
	/// </summary>
	private sealed record TryFrame(IReadOnlyDictionary<TypeIdentity, MirBlockId> Dispatch);

	/// <summary>
	/// Creates a lowering session, selects supported defer registrations and computes per-owner action counts.
	/// </summary>
	private BodyLowerer(HirBody source, Func<HirBody, MirLoweringResult>? lowerGenerated = null)
	{
		_source = source;
		_lowerGenerated = lowerGenerated;
		_builder = new MirBuilder(source);
		SelectDynamicDefers(source.Root, []);
		var actionCounts = source.Operations
			.OfType<HirDefer>()
			.GroupBy(action => action.Scope)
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
		IMirOwnershipEffectFactsSupplier? effectFactsSupplier = null, bool allowPrivateRelease = false)
	{
		if (input is HirUnavailableBody unavailable)
		{
			return new MirUnavailableBody(
				MirUnavailableKind.UnavailableHir,
				unavailable.Origin,
				unavailable.Kind.ToString(),
				unavailable);
		}

		if (input is not HirConcreteBody concrete)
			throw new ArgumentException("Unknown HIR result.", nameof(input));

		var body = concrete.Body;
		if (effects is not null && !effects.AppliesTo(body))
		{
			effects = null;
		}

		if (!HirVerifier.TryValidate(body, inferBackingTransfers: false, out var failure))
		{
			if (!HirVerifier.TryValidate(body, inferBackingTransfers: true, out failure))
			{
				return new MirUnavailableBody(
					MirUnavailableKind.InvalidHir,
					body.Root.Origin,
					failure?.ToString() ?? "Invalid concrete HIR.");
			}
		}

		if (HasUnsupportedTypeContract(body))
		{
			return new MirUnavailableBody(
				MirUnavailableKind.UnsupportedOperation,
				body.Root.Origin,
				"Unsupported storage or callable contract.");
		}

		try
		{
			var planFailurePrefix = "Elaborated graph failed ownership obligation planning: ";
			var loweringFailureMessage = "Lowered graph failed structural verification.";
			var elaborationFailureMessage = "Elaborated graph failed structural verification.";
			var graph = new BodyLowerer(body, lowerGenerated).Build();
			if (!MirSemanticVerifier.TryVerifySymbolic(graph, out var exitCleanup, effects: effects))
			{
				var privateDispositions = new Dictionary<MirExitSite, ImmutableArray<MirBackingDisposition>>();
				var privateCleanup = ImmutableDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>>.Empty;
				var privateGraph = graph with { PrivateBackingRelease = true };

				if (!allowPrivateRelease || effects is null)
				{
					return CreateInvalidGraphFailure(body.Root.Origin, loweringFailureMessage);
				}

				if (!MirSemanticVerifier.TryVerifyPrivateBackingReleases(privateGraph, effects, out privateCleanup, privateDispositions))
				{
					return CreateInvalidGraphFailure(body.Root.Origin, loweringFailureMessage);
				}

				if (!MirBackingReceipts.MatchesPrivate(privateGraph, privateCleanup, privateDispositions))
				{
					return CreateInvalidGraphFailure(body.Root.Origin, loweringFailureMessage);
				}

				if (!privateDispositions.Values.Any(owners => !owners.IsEmpty))
				{
					return CreateInvalidGraphFailure(body.Root.Origin, loweringFailureMessage);
				}

				graph = privateGraph with
				{
					ExitCleanup = privateCleanup,
					DropRecipes = MirDropRecipes.Create(privateGraph, effects),
					GraphState = MirGraphState.StructurallyValid
				};
				graph = new MirCleanupElaboration(graph, effects).Elaborate();
				graph = graph with { GraphState = MirGraphState.Verified };
				var privateChecked = new Dictionary<MirExitSite, ImmutableArray<MirBackingDisposition>>();
				if (!MirSemanticVerifier.IsValid(graph, effects, privateChecked))
				{
					return CreateInvalidGraphFailure(body.Root.Origin, elaborationFailureMessage);
				}

				if (backingDispositions is not null)
				{
					foreach (var pair in privateChecked)
					{
						backingDispositions.Add(pair.Key, pair.Value);
					}
				}

				return Finish(graph, effects, effectFactsSupplier, body, planFailurePrefix);
			}

			graph = graph with
			{
				ExitCleanup = exitCleanup,
				DropRecipes = MirDropRecipes.Create(graph, effects),
				GraphState = MirGraphState.StructurallyValid
			};
			graph = new MirCleanupElaboration(graph, effects).Elaborate();
			graph = graph with { GraphState = MirGraphState.Verified };

			if (!MirSemanticVerifier.IsValid(graph, effects, backingDispositions))
			{
				return CreateInvalidGraphFailure(body.Root.Origin, elaborationFailureMessage);
			}

			return Finish(graph, effects, effectFactsSupplier, body, planFailurePrefix);
		}
		catch (UnsupportedOperation error)
		{
			return new MirUnavailableBody(
				MirUnavailableKind.UnsupportedOperation,
				error.Origin,
				error.Message);
		}

		// <summary>
		// Plans cleanup facts and verifies the final effect revision receipt before publishing a lowered body.
		// </summary>
		MirLoweringResult Finish(MirBody graph, MirCallEffects? effects, IMirOwnershipEffectFactsSupplier? supplier,
			HirBody body, string planFailurePrefix)
		{
			graph = graph with { CleanupFacts = MirCleanupPlanner.Build(graph, effects: effects) };

			if (!MirCleanupPlanner.Validate(graph, graph.CleanupFacts, out var cleanupFailure))
			{
				return new MirUnavailableBody(
					MirUnavailableKind.InvalidGraph,
					body.Root.Origin,
					planFailurePrefix + cleanupFailure);
			}

			if (supplier is not null)
			{
				if (!MirEffectRevisionBoundary.TrySupplyReceipt(supplier, graph, effects, out _))
				{
					var receiptFailureMessage = "Final ownership and effect revision receipt was rejected.";

					return new MirUnavailableBody(
						MirUnavailableKind.InvalidGraph,
						body.Root.Origin,
						receiptFailureMessage);
				}
			}

			return new MirLoweredBody(graph);
		}
	}

	/// <summary>
	/// Checks whether the body signature or any local type exceeds the supported MIR value contracts.
	/// </summary>
	private static bool HasUnsupportedTypeContract(HirBody body)
	{
		if (!MirTypeContracts.SupportsSignature(body.Signature, body.StorageShapes))
			return true;

		if (body.Locals.Any(local => !MirTypeContracts.SupportsValue(local.Type, body.StorageShapes)))
		{
			return true;
		}

		return false;
	}

	/// <summary>
	/// Creates a structural verification failure result bound to the current body origin.
	/// </summary>
	private static MirUnavailableBody CreateInvalidGraphFailure(HirOrigin origin, string failureReason)
	{
		return new MirUnavailableBody(MirUnavailableKind.InvalidGraph, origin, failureReason);
	}

	/// <summary>
	/// Verified production path for selecting backing transfers. The
	/// provisional source is never published; only strict verified lowering
	/// of the converged checked HIR is returned.
	/// </summary>
	internal static (HirBody Source, MirBody Graph)? InferVerifiedBackingTransfers(HirBody source, out string? failure, MirCallEffects? effects = null)
	{
		failure = null;

		if (HasInvalidBackingInferenceSource(source))
			return Reject("Provisional HIR failed the backing inference contract.", out failure);

		try
		{
			var graph = new BodyLowerer(source).Build();
			var selected = new Dictionary<MirBlockId, ImmutableArray<MirPlaceId>>();
			var callerEffects = effects?.ForBackingInferenceCaller(source);
			if (!MirSemanticVerifier.TryVerifySymbolic(graph, out _, effects: callerEffects, inferredTransfers: selected))
			{
				return Reject("Provisional MIR failed symbolic backing verification.", out failure);
			}

			var returns = new Dictionary<HirOperationId, ImmutableArray<HirLocalId>>();

			foreach (var block in graph.Blocks.Where(block => block.Terminator is MirReturn))
			{
				var returned = (MirReturn)block.Terminator;
				if (returned.SourceReturn is not { } site)
				{
					return Reject("An inferred terminal backing set has no unique source return.", out failure);
				}

				if (!selected.TryGetValue(block.Id, out var reservations))
				{
					return Reject("An inferred terminal backing set has no unique source return.", out failure);
				}

				var backingLocals = reservations
					.Select(reservation => ((MirHeapReserve)graph.Blocks[reservation.Block.Ordinal].Instructions[reservation.Ordinal]).Local)
					.ToImmutableArray();
				var wasAdded = returns.TryAdd(site, backingLocals);
				if (!wasAdded)
				{
					return Reject("An inferred terminal backing set has no unique source return.", out failure);
				}
			}

			var sourceReturns = source.Operations
				.OfType<HirReturn>()
				.ToArray();
			if (returns.Count != sourceReturns.Length || sourceReturns.Any(returned => !returns.ContainsKey(returned.Id)))
			{
				return Reject("Not every source return has a verified terminal backing set.", out failure);
			}

			var checkedOperations = source.Operations
				.Select(operation => operation is HirReturn returned
					? returned with { TransferredBackings = returns[returned.Id] }
					: operation);
			var checkedSource = source with
			{
				Operations = [.. checkedOperations]
			};
			var checkedEffects = effects?.ForBackingInferenceCaller(checkedSource);
			var loweringResult = Lower(new HirConcreteBody(checkedSource), checkedEffects);
			if (loweringResult is MirLoweredBody lowered)
				return (checkedSource, lowered.Body);

			failure = loweringResult is MirUnavailableBody unavailable
				? unavailable.Reason
				: "Strict backing lowering failed.";

			return null;
		}
		catch (UnsupportedOperation error)
		{
			failure = error.Message;

			return null;
		}

		// <summary>
		// Records the backing inference failure message and returns no verified result.
		// </summary>
		(HirBody Source, MirBody Graph)? Reject(string message, out string? rejectedFailure)
		{
			rejectedFailure = message;

			return null;
		}
	}

	/// <summary>
	/// Checks whether the source body falls outside the conservative backing-transfer inference contract.
	/// </summary>
	private static bool HasInvalidBackingInferenceSource(HirBody source)
	{
		if (source.AllowsUnsafe)
			return true;

		if (source.ConstructorOwner is not null)
			return true;

		if (source.DestructorOwner is not null)
			return true;

		if (source.NativeExport is not null)
			return true;

		if (!source.Locals.Any(local => local.IsHeapAllocated))
			return true;

		if (!HirVerifier.IsValid(source, inferBackingTransfers: true))
			return true;

		if (!SupportsBackingInferenceCleanup(source))
			return true;

		if (!HirVerifier.IsBackingInferenceStorage(source, source.Signature.ReturnType))
			return true;

		return false;
	}

	/// <summary>
	/// Verified production path for private backing-release evidence from
	/// the independent private backing proof. Only verified exit programs
	/// and receipts are returned.
	/// </summary>
	internal static (MirBody Graph, ImmutableDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>> Releases)? InferVerifiedPrivateBackingReleases(
		HirBody source, MirCallEffects? effects, out string? failure,
		out ImmutableDictionary<MirExitSite, ImmutableArray<MirBackingDisposition>> dispositions)
	{
		dispositions = ImmutableDictionary<MirExitSite, ImmutableArray<MirBackingDisposition>>.Empty;
		failure = null;

		if (effects is null)
			return Reject("Private backing inference requires call-effect evidence.", out failure);

		if (!HirVerifier.IsValid(source, inferBackingTransfers: true))
			return Reject("Provisional HIR failed private backing structural verification.", out failure);

		if (!SupportsBackingInferenceCleanup(source))
			return Reject("Provisional HIR is outside the private backing cleanup or return storage contract.", out failure);

		if (!HirVerifier.IsBackingInferenceStorage(source, source.Signature.ReturnType))
			return Reject("Provisional HIR is outside the private backing cleanup or return storage contract.", out failure);

		try
		{
			var graph = new BodyLowerer(source).Build();
			var checkedDispositions = new Dictionary<MirExitSite, ImmutableArray<MirBackingDisposition>>();
			if (!MirSemanticVerifier.TryVerifyPrivateBackingReleases(graph, effects.ForBackingInferenceCaller(source), out var releases, checkedDispositions))
			{
				return Reject("Provisional MIR failed independent private backing verification.", out failure);
			}

			if (!MirBackingReceipts.MatchesPrivate(graph, releases, checkedDispositions))
			{
				return Reject("Private backing receipts do not match the checked exit program.", out failure);
			}

			if (!checkedDispositions.Values.Any(owners => !owners.IsEmpty))
			{
				return Reject("Verified private backing graph has no active exiting backing.", out failure);
			}

			dispositions = checkedDispositions.ToImmutableDictionary();

			return (graph, releases);
		}
		catch (UnsupportedOperation exception)
		{
			failure = exception.Message;

			return null;
		}

		// <summary>
		// Records the private backing inference failure message and returns no verified result.
		// </summary>
		(MirBody Graph, ImmutableDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>> Releases)? Reject(
			string message,
			out string? rejectedFailure)
		{
			rejectedFailure = message;

			return null;
		}
	}

	/// <summary>
	/// Both transfer and release-only inference require an independently
	/// checked scalar-field iterator owner. The MIR verifier checks its
	/// actual destruction and invocation contracts.
	/// </summary>
	private static bool SupportsBackingInferenceCleanup(HirBody source)
	{
		foreach (var operation in source.Operations)
		{
			if (HasUnsupportedCleanupShape(source, operation))
				return false;
		}

		return true;
	}

	/// <summary>
	/// Checks whether one operation carries an iterator or defer capture shape outside backing inference cleanup.
	/// </summary>
	private static bool HasUnsupportedCleanupShape(HirBody source, HirOperation operation)
	{
		if (operation is HirForeach { RequiresIteratorCleanup: true } loop)
		{
			if (HasUnsupportedIteratorShape(source, loop))
				return true;
		}

		if (operation is HirDefer defer)
		{
			return defer.Captures.Any(capture => IsUnsupportedDeferCapture(source, defer, capture));
		}

		return false;
	}

	/// <summary>
	/// Checks whether an iterator cleanup requires a missing or non-scalar-field struct destructor shape.
	/// </summary>
	private static bool HasUnsupportedIteratorShape(HirBody source, HirForeach loop)
	{
		if (loop.Iterator is not { } iterator)
			return true;

		if (source.StorageShapes.GetValueOrDefault(source.Locals[iterator.Ordinal].Type) is not HirStructShape { Destructor: not null } shape)
		{
			return true;
		}

		return !shape.Fields.All(field => ScalarPrimitiveFacts.IsScalar(field.Type));
	}

	/// <summary>
	/// Checks whether one deferred capture requires cleanup transport outside the scalar-or-owner contract.
	/// </summary>
	private static bool IsUnsupportedDeferCapture(HirBody source, HirDefer defer, HirLocalId capture)
	{
		var local = source.Locals[capture.Ordinal];
		if (ScalarPrimitiveFacts.IsScalar(local.Type))
			return false;

		if (local.IsHeapAllocated)
			return true;

		if (!defer.OwnerCaptures.Any(transfer => transfer.Source == capture))
			return true;

		return !HirDeferOwnerCapture.SupportsTransport(local.Type, source.StorageShapes);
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
				case HirDefer defer when SupportsDynamicDefer(_source, defer):
					var owner = ancestors.FindIndex(frame => frame.Scope == defer.Scope);
					if (owner >= 0)
					{
						if (!_dynamicDefers.TryGetValue(defer.Scope, out var candidates))
						{
							candidates = [];
							_dynamicDefers.Add(defer.Scope, candidates);
						}

						candidates.Add((defer, RequiresVariableDefer(ancestors, owner, defer, region)));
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

	/// <summary>
	/// Checks whether every deferred capture is scalar or has an owner-capture transfer for its source.
	/// </summary>
	private static bool SupportsDynamicDefer(HirBody source, HirDefer defer)
	{
		foreach (var capture in defer.Captures)
		{
			if (ScalarPrimitiveFacts.IsScalar(source.Locals[capture.Ordinal].Type))
				continue;

			if (!defer.OwnerCaptures.Any(transfer => transfer.Source == capture))
				return false;
		}

		return true;
	}

	/// <summary>
	/// Checks whether a defer site needs ordered stack activation because of variable or cross-scope captures.
	/// </summary>
	private static bool RequiresVariableDefer(List<(HirRegionId Scope, bool Variable)> ancestors, int ownerIndex,
		HirDefer defer, HirRegion region)
	{
		var hasVariableAncestor = ancestors
			.Skip(ownerIndex + 1)
			.Any(frame => frame.Variable);
		if (hasVariableAncestor)
			return true;

		if (defer.Scope == region.Id)
			return false;

		return !defer.Captures.IsEmpty;
	}

	/// <summary>
	/// Lowers the root region, seals the graph and records allocation and reachable trap panic plans.
	/// </summary>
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

		var graph = _builder.SealGraph(entry);
		var withAllocations = _allocationPlans.Count == 0
			? graph
			: graph with { AllocationPlans = [.. _allocationPlans] };
		var panicPlans = new List<MirPanicPlan>();
		var flow = MirControlFlow.Create(withAllocations);

		foreach (var block in withAllocations.Blocks)
		{
			if (block.Terminator is not MirTrap trap)
				continue;

			if (flow is not null && !flow.IsReachable(block.Id))
				continue;

			panicPlans.Add(MirPanicPlan.ForTrap(trap, block.Id));
		}

		return panicPlans.Count == 0
			? withAllocations
			: withAllocations with { PanicPlans = [.. panicPlans] };
	}
}
