using System.Collections.Immutable;
using Cvolo.Analysis.Formatting;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Lowers normalized scalar and non-owning Result control from selected HIR.
/// No lookup, syntax rewriting or source type inference is performed.
/// Unimplemented operation families cannot publish a partial graph.
/// </summary>
internal sealed class MirLowerer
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

	private MirLowerer(HirBody source, Func<HirBody, MirLoweringResult>? lowerGenerated = null)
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
				_dynamicDefers.Remove(owner);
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
		Func<HirBody, MirLoweringResult>? lowerGenerated = null)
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
			var graph = new MirLowerer(body, lowerGenerated).Build();
			if (!MirStructuralVerifier.TryVerifySymbolic(graph, out var exitCleanup, effects: effects))
				return new MirUnavailableBody(MirUnavailableKind.InvalidGraph, body.Root.Origin, "Lowered graph failed structural verification.");

			graph = graph with { ExitCleanup = exitCleanup, DropRecipes = MirDropRecipes.Create(graph, effects), GraphState = MirGraphState.StructurallyValid };
			graph = new MirCleanupElaboration(graph, effects).Elaborate();
			graph = graph with { GraphState = MirGraphState.Verified };
			if (!MirStructuralVerifier.IsValid(graph, effects, backingDispositions))
				return new MirUnavailableBody(MirUnavailableKind.InvalidGraph, body.Root.Origin, "Elaborated graph failed structural verification.");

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
	internal static (HirBody Source, MirBody Graph)? InferBackingTransfers(HirBody source, MirCallEffects? effects = null)
	{
		return InferBackingTransfers(source, out _, effects);
	}

	/// <summary>
	/// Reports the failing verification boundary without publishing a
	/// provisional graph or a partial backing selection.
	/// </summary>
	internal static (HirBody Source, MirBody Graph)? InferBackingTransfers(HirBody source, out string? failure, MirCallEffects? effects = null)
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
			var graph = new MirLowerer(source).Build();
			var selected = new Dictionary<MirBlockId, ImmutableArray<MirPlaceId>>();
			var callerEffects = effects?.ForBackingInferenceCaller(source);
			if (!MirStructuralVerifier.TryVerifySymbolic(graph, out _, effects: callerEffects, inferredTransfers: selected))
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
				Operations = source.Operations.Select(operation => operation is HirReturn returned
					? returned with { TransferredBackings = returns[returned.Id] } : operation).ToImmutableArray()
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
	internal static (MirBody Graph, ImmutableDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>> Releases)? InferPrivateBackingReleases(HirBody source, MirCallEffects? effects)
	{
		return InferPrivateBackingReleases(source, effects, out _);
	}

	/// <summary>
	/// Reports the rejected proof stage for independent regression
	/// diagnostics. The failure text confers no release authority;
	/// callers still require the same successful verified graph.
	/// </summary>
	internal static (MirBody Graph, ImmutableDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>> Releases)? InferPrivateBackingReleases(HirBody source, MirCallEffects? effects, out string? failure)
	{
		return InferPrivateBackingReleases(source, effects, out failure, out _);
	}

	/// <summary>
	/// Returns reservation-level dispositions from the same successful
	/// activation proof. Unresolved owners carry no release authority.
	/// Failed queries and graphs without active exiting reservations
	/// publish no evidence. An empty release set may still have unresolved owners.
	/// </summary>
	internal static (MirBody Graph, ImmutableDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>> Releases)? InferPrivateBackingReleases(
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
			var graph = new MirLowerer(source).Build();
			var checkedDispositions = new Dictionary<MirExitSite, ImmutableArray<MirBackingDisposition>>();
			if (!MirStructuralVerifier.TryVerifyPrivateBackingReleases(graph, effects.ForBackingInferenceCaller(source), out var releases, checkedDispositions))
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

						candidates.Add((defer, ancestors.Skip(owner + 1).Any(frame => frame.Variable)
							|| defer.Scope != region.Id && !defer.Captures.IsEmpty));
					}
					break;

				case HirBlock block:
					SelectDynamicDefers(block.Body, ancestors);
					break;

				case HirIf branch:
					SelectDynamicDefers(branch.Then, ancestors, true);
					if (branch.Else is { } alternative)
						SelectDynamicDefers(alternative, ancestors, true);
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

	private MirValueId? LowerRegion(HirRegion region, TryFrame? attempt = null, HirOperationId? result = null)
	{
		var frame = new ExitFrame(region.Id);
		_exitFrames.Add(frame);
		if (_dynamicDefers.TryGetValue(region.Id, out var candidates))
		{
			var useCount = candidates.Count == 1 && candidates[0].Defer.Captures.IsEmpty;
			foreach (var (defer, _) in candidates)
			{
				var action = CreateCleanup(defer.Action, defer.Scope, defer.Id, defer.Origin,
					isCounted: useCount, isStacked: !useCount);
				frame.Actions.Add(action);
				_dynamicActions.Add(defer.Id, action);
			}
		}

		foreach (var id in region.Statements)
		{
			var operation = _source.GetOperation(id);
			if (_builder.Current is null)
				throw new UnsupportedOperation(operation.Origin, "Unreachable statement lowering is not supported in this slice.");

			switch (operation)
			{
				case HirDeclaration declaration:
					LowerDeclaration(declaration);
					break;

				case HirHeapDeclaration allocation:
					LowerHeapDeclaration(allocation);
					break;

				case HirAssignment assignment:
					LowerAssignment(assignment);
					break;

				case HirCompoundAssignment compound:
					LowerCompound(compound);
					break;

				case HirOwnedReplace replacement:
					LowerReplacement(replacement);
					break;

				case HirUnionStore store:
					LowerUnionStore(store);
					break;

				case HirConsoleFormat formatting:
					LowerConsoleFormat(formatting);
					break;

				case HirFormatterWrite write:
					LowerFormatterWrite(write);
					break;

				case HirExpressionStatement statement:
					LowerDiscard(statement.Value);
					break;

				case HirDiscard discard:
					LowerDiscard(discard.Value);
					break;

				case HirCatchDiscard discardedCatch:
					LowerCatchDiscard(discardedCatch);
					break;

				case HirReturn returned:
					LowerReturn(returned);
					break;

				case HirDefer defer:
					RegisterDefer(defer, region.Id);
					break;

				case HirTry attemptRegion:
					LowerTry(attemptRegion, region.Id);
					break;

				case HirTryStep step when attempt is not null:
					LowerTryStep(step, attempt);
					break;

				case HirIf conditional:
					LowerIf(conditional, region.Id);
					break;

				case HirSwitch dispatch:
					LowerSwitch(dispatch, region.Id);
					break;

				case HirWhile loop:
					LowerWhile(loop, region.Id);
					break;

				case HirFor loop:
					LowerFor(loop, region.Id);
					break;

				case HirForeach loop:
					LowerForeach(loop, region.Id);
					break;

				case HirJump jump:
					LowerJump(jump);
					break;

				case HirBlock block:
					LowerBlock(block, region.Id);
					break;

				default:
					throw Unsupported(operation);
			}
		}

		MirValueId? staged = null;
		if (_builder.Current is not null)
		{
			if (result is { } value)
				staged = LowerValue(value);

			var type = result is { } operand ? ((HirValue)_source.GetOperation(operand)).Type : null;
			staged = RouteThroughCleanups(frame.Actions.AsEnumerable().Reverse(), region.Origin, staged, type);
		}

		_exitFrames.RemoveAt(_exitFrames.Count - 1);
		foreach (var action in frame.Actions)
		{
			FinishCleanup(action);
		}

		return staged;
	}

	/// <summary>
	/// Stages a return before the first exit action. Each nested lexical
	/// frame is discharged from inside out, preserving the actual value
	/// rather than reading its original source after cleanup.
	/// </summary>
	private void LowerReturn(HirReturn returned)
	{
		if (_cleanupDepth != 0)
			throw Unsupported(returned);

		MirValueId? value = returned.Value is { } operand ? LowerValue(operand) : null;
		var actions = _exitFrames.AsEnumerable().Reverse().SelectMany(frame => frame.Actions.AsEnumerable().Reverse());
		value = RouteThroughCleanups(actions, returned.Origin, value, value.HasValue ? _source.Signature.ReturnType : null, returned.Id);
		if (_builder.Current is not null)
		{
			var transferredBackings = ImmutableArray.CreateBuilder<MirPlaceId>(returned.TransferredBackings.Length);
			foreach (var backing in returned.TransferredBackings)
			{
				if (!_heapReservations.TryGetValue(backing, out var reservation))
					throw Unsupported(returned);

				transferredBackings.Add(reservation);
			}

			_builder.Terminate(new MirReturn(returned.Origin, value, _builder.ExitPath())
			{
				TransferredBackings = transferredBackings.MoveToImmutable(),
				HasExactBackingSelection = returned.HasExactBackingSelection,
				SourceReturn = returned.Id
			});
		}
	}

	/// <summary>
	/// A targeted action belongs to the selected enclosing activation.
	/// A cross-scope scalar capture is admissible only through an ordered
	/// registration stack whose snapshot lifetime is independent of the child.
	/// </summary>
	private void RegisterDefer(HirDefer defer, HirRegionId scope)
	{
		if (_cleanupDepth != 0 || defer.Scope != scope && (!defer.IsTargeted
			|| !defer.Captures.IsEmpty && !_dynamicActions.ContainsKey(defer.Id)))
			throw Unsupported(defer);

		var frame = _exitFrames.LastOrDefault(candidate => candidate.Scope == defer.Scope);
		if (frame is null)
			throw Unsupported(defer);

		if (!_dynamicActions.TryGetValue(defer.Id, out var action))
		{
			if (!defer.OwnerCaptures.IsEmpty)
				throw Unsupported(defer);

			action = CreateCleanup(defer.Action, defer.Scope, defer.Id, defer.Origin);
			frame.Actions.Add(action);
		}

		var snapshots = ImmutableArray.CreateBuilder<MirDeferSnapshot>();
		foreach (var capture in defer.Captures)
		{
			var local = _source.Locals[capture.Ordinal];
			var transfer = defer.OwnerCaptures.SingleOrDefault(candidate => candidate.Source == capture);
			if (transfer is null && !ScalarPrimitiveFacts.IsScalar(local.Type))
				continue;

			var address = _builder.AppendPlace(new MirLocalAddress(defer.Origin, local.Type, false, capture));
			MirValueId value;
			if (transfer is null)
			{
				value = _builder.AppendValue(new MirRead(defer.Origin, local.Type, address));
			}
			else
			{
				var arrayState = _source.StorageShapes.GetValueOrDefault(local.Type) is HirArrayShape array
					? new OwnershipArrayStatePlan(array.Type, array.Element, array.Extent) : null;
				value = _builder.AppendValue(new MirStageMove(defer.Origin, local.Type, address, false) { ArrayState = arrayState });
			}
			snapshots.Add(new MirDeferSnapshot(capture, value)
			{
				Destination = transfer?.Destination,
				FieldStateCount = transfer is null ? 0 : HirDeferOwnerCapture.GetFieldStateCount(local.Type, _source.StorageShapes)
			});
		}

		_builder.Append(new MirDeferRegister(defer.Origin, defer.Id, action.Plan.Scope, defer.Captures)
		{
			Snapshots = snapshots.ToImmutable()
		});
	}

	private CleanupAction CreateCleanup(HirRegion region, HirRegionId owner, HirOperationId? registration, HirOrigin origin, bool isCounted = false, bool isStacked = false)
	{
		_builder.AddScope(region, owner);
		var plan = new MirCleanupAction(region.Id, _builder.CreateBlock(region.Id), registration, origin) { IsCounted = isCounted, IsStacked = isStacked };
		_builder.AddCleanupAction(plan);
		return new CleanupAction(region, owner, plan);
	}

	/// <summary>
	/// Connects each actual exit to the shared action graph, in logical
	/// order. Its continuation carries the original staged value through
	/// the action, if any. The shared body is lowered on first invocation
	/// so a nonreturning action never manufactures a normal continuation.
	/// </summary>
	private MirValueId? RouteThroughCleanups(IEnumerable<CleanupAction> actions, HirOrigin origin, MirValueId? staged, TypeIdentity? type, HirOperationId? transfer = null)
	{
		if (staged.HasValue != (type is not null))
			throw new InvalidOperationException("Cleanup continuation requires an exact staged type.");

		var ordered = actions.ToArray();
		var stacks = ordered.Where(action => action.Plan.IsStacked).ToLookup(action => action.Owner);
		var drained = new HashSet<HirRegionId>();
		var ordinal = 0;
		foreach (var action in ordered)
		{
			if (action.Plan.IsStacked)
			{
				if (drained.Add(action.Owner))
					staged = DrainStackedActions(action.Owner, stacks[action.Owner], origin, staged, type, NextBoundary());

				continue;
			}

			if (action.Plan.IsCounted)
			{
				staged = DrainCountedAction(action, origin, staged, type, NextBoundary());
				continue;
			}

			PrepareCleanup(action);
			var invocation = _builder.Current ?? throw new InvalidOperationException("Cleanup invocation requires an open block.");
			var entry = _builder.Edge(action.Plan.Entry) with { CleanupBoundary = NextBoundary() };
			_builder.Terminate(new MirEnterCleanup(origin, action.Plan.Scope, entry, staged));
			if (action.Resume is null)
				return null;

			var continuation = _builder.CreateBlock(action.Owner);
			action.Routes.Add((invocation, continuation));
			_builder.SelectBlock(continuation);
			if (type is not null)
				staged = _builder.AppendValue(new MirCleanupValue(origin, type, invocation));
		}

		return staged;

		MirCleanupBoundary? NextBoundary()
		{
			return transfer is { } site ? new MirCleanupBoundary(site, ordinal++) : null;
		}
	}

	/// <summary>
	/// A counted drain carries the already staged continuation through
	/// every invocation. No return expression or action registration is
	/// evaluated again. The empty edge alone completes the drain.
	/// </summary>
	private MirValueId? DrainCountedAction(CleanupAction action, HirOrigin origin, MirValueId? staged, TypeIdentity? type, MirCleanupBoundary? boundary)
	{
		PrepareCleanup(action);
		var check = _builder.CreateBlock(action.Owner);
		var invoke = _builder.CreateBlock(action.Owner);
		var done = _builder.CreateBlock(action.Owner);
		Goto(origin, check, staged, boundary: boundary);

		_builder.SelectBlock(check);
		MirValueId? parameter = type is null ? null : _builder.AppendValue(new MirBlockParameter(origin, type));
		var empty = _builder.Edge(done);
		if (parameter is { } value)
			empty = empty with { Arguments = [value] };

		_builder.Terminate(new MirDeferPending(origin, action.Plan.Scope, _builder.Edge(invoke), empty));
		_builder.SelectBlock(invoke);
		_builder.Terminate(new MirEnterCleanup(origin, action.Plan.Scope, _builder.Edge(action.Plan.Entry), parameter));
		if (action.Resume is not null)
		{
			var resume = _builder.CreateBlock(action.Owner);
			action.Routes.Add((invoke, resume));
			_builder.SelectBlock(resume);
			MirValueId? returned = type is null ? null : _builder.AppendValue(new MirCleanupValue(origin, type, invoke));
			Goto(origin, check, returned);
		}

		_builder.SelectBlock(done);
		return type is null ? null : _builder.AppendValue(new MirBlockParameter(origin, type));
	}

	/// <summary>
	/// All actions of the owner share one dispatch loop. A successful
	/// invocation returns to the same dispatch with the staged value;
	/// only the empty stack permits the owner exit to continue.
	/// </summary>
	private MirValueId? DrainStackedActions(HirRegionId owner, IEnumerable<CleanupAction> actions, HirOrigin origin, MirValueId? staged, TypeIdentity? type, MirCleanupBoundary? boundary)
	{
		var check = _builder.CreateBlock(owner);
		var done = _builder.CreateBlock(owner);
		var routes = actions.Select(action => (Action: action, Invoke: _builder.CreateBlock(owner))).ToArray();
		foreach (var (action, _) in routes)
		{
			PrepareCleanup(action);
		}
		Goto(origin, check, staged, boundary: boundary);

		_builder.SelectBlock(check);
		MirValueId? parameter = type is null ? null : _builder.AppendValue(new MirBlockParameter(origin, type));
		var empty = _builder.Edge(done);
		if (parameter is { } value)
			empty = empty with { Arguments = [value] };

		var arms = routes.Select(route => new MirDeferDispatchArm(route.Action.Plan.Scope, _builder.Edge(route.Invoke))).ToImmutableArray();
		_builder.Terminate(new MirDeferDispatch(origin, owner, arms, empty));
		foreach (var (action, invoke) in routes)
		{
			_builder.SelectBlock(invoke);
			_builder.Terminate(new MirEnterCleanup(origin, action.Plan.Scope, _builder.Edge(action.Plan.Entry), parameter));
			if (action.Resume is null)
				continue;

			var resume = _builder.CreateBlock(owner);
			action.Routes.Add((invoke, resume));
			_builder.SelectBlock(resume);
			MirValueId? returned = type is null ? null : _builder.AppendValue(new MirCleanupValue(origin, type, invoke));
			Goto(origin, check, returned);
		}

		_builder.SelectBlock(done);
		return type is null ? null : _builder.AppendValue(new MirBlockParameter(origin, type));
	}

	/// <summary>
	/// Lower the action exactly once, retaining its open normal exit only
	/// if one exists. Invocation sites do not execute the action inline.
	/// </summary>
	private void PrepareCleanup(CleanupAction action)
	{
		if (action.Prepared)
			return;

		var previous = _builder.Current;
		_builder.SelectBlock(action.Plan.Entry);
		var previousDefer = _activeDefer;
		_activeDefer = action.Plan.Registration is { } registration ? (HirDefer)_source.GetOperation(registration) : null;
		_cleanupDepth++;
		try
		{
			if (_activeDefer is { } defer)
			{
				foreach (var capture in defer.OwnerCaptures)
				{
					var local = _source.Locals[capture.Destination.Ordinal];
					_builder.Append(new MirStorageBegin(local.Origin, local.Id));
					var value = _builder.AppendValue(new MirTakeDeferOwner(defer.Origin, local.Type, action.Plan.Scope, capture.Source)
					{
						FieldStateCount = HirDeferOwnerCapture.GetFieldStateCount(local.Type, _source.StorageShapes)
					});
					_builder.Append(new MirInitialize(local.Origin, local.Id, value));
				}
			}

			LowerRegion(action.Region);
		}
		finally
		{
			_cleanupDepth--;
			_activeDefer = previousDefer;
		}
		action.Resume = _builder.Current;
		action.Prepared = true;
		if (previous is { } continuation)
			_builder.SelectBlock(continuation);
	}

	/// <summary>
	/// Seal the shared normal exit after all invocation routes are known.
	/// A dormant action retains its independently checked body but has
	/// no outgoing invocation route. A nonreturning action has no resume.
	/// </summary>
	private void FinishCleanup(CleanupAction action)
	{
		var previous = _builder.Current;
		PrepareCleanup(action);
		if (action.Resume is not { } resume)
			return;
		_builder.SelectBlock(resume);
		var routes = action.Routes.Select(route => new MirCleanupRoute(route.Invocation,
			MarkNormalCompletion(_builder.Edge(route.Continuation), action.Region))).ToImmutableArray();
		_builder.Terminate(new MirResumeCleanup(action.Plan.Origin, action.Plan.Scope, routes));
		if (previous is { } continuation)
			_builder.SelectBlock(continuation);
	}

	private void LowerIf(HirIf conditional, HirRegionId scope)
	{
		MirValueId? subject = null;
		HirVariantTest? pattern = null;
		MirValueId condition;
		if (conditional.PatternBinding is not null)
		{
			pattern = (HirVariantTest)_source.GetOperation(conditional.Condition);
			subject = LowerPatternSubject(pattern.Operand, pattern.Union);
			condition = _builder.AppendValue(new MirVariantTest(pattern.Origin, subject.Value, pattern.VariantOrdinal));
		}
		else
		{
			condition = LowerValue(conditional.Condition);
		}

		_builder.AddScope(conditional.Then, scope);
		var thenEntry = _builder.CreateBlock(conditional.Then.Id);

		if (conditional.Else is not { } alternative)
		{
			var join = _builder.CreateBlock(scope);
			_builder.Terminate(new MirBranch(conditional.Origin, condition, _builder.Edge(thenEntry), _builder.Edge(join)));
			_builder.SelectBlock(thenEntry);
			BindPattern();
			LowerRegion(conditional.Then);
			if (_builder.Current is not null)
				Goto(conditional.Origin, join, completedScope: conditional.Then);

			_builder.SelectBlock(join);
			return;
		}

		_builder.AddScope(alternative, scope);
		var elseEntry = _builder.CreateBlock(alternative.Id);
		_builder.Terminate(new MirBranch(conditional.Origin, condition, _builder.Edge(thenEntry), _builder.Edge(elseEntry)));

		_builder.SelectBlock(thenEntry);
		BindPattern();
		LowerRegion(conditional.Then);
		var thenExit = _builder.Current;

		_builder.SelectBlock(elseEntry);
		LowerRegion(alternative);
		var elseExit = _builder.Current;

		if (thenExit is null && elseExit is null)
			return;

		var continuation = _builder.CreateBlock(scope);
		if (thenExit is { } thenBlock)
		{
			_builder.SelectBlock(thenBlock);
			Goto(conditional.Origin, continuation, completedScope: conditional.Then);
		}

		if (elseExit is { } elseBlock)
		{
			_builder.SelectBlock(elseBlock);
			Goto(conditional.Origin, continuation, completedScope: alternative);
		}

		_builder.SelectBlock(continuation);

		void BindPattern()
		{
			if (conditional.PatternBinding is { } binding)
				InitializePattern(binding, pattern!.Origin, subject!.Value, pattern.Union, pattern.VariantOrdinal);
		}
	}

	private MirValueId LowerPatternSubject(HirOperationId id, TypeIdentity owner)
	{
		var operand = (HirValue)_source.GetOperation(id);
		if (!Equals(MirTypeContracts.PatternOwner(operand.Type, _source.StorageShapes), owner))
			throw Unsupported(operand);

		return LowerValue(id);
	}

	private void InitializePattern(HirLocalId binding, HirOrigin origin, MirValueId subject, TypeIdentity owner, int variant)
	{
		var local = _source.Locals[binding.Ordinal];
		if (IsOwned(local.Type))
			throw new UnsupportedOperation(origin, "Pattern cannot copy owning storage.");

		_builder.Append(new MirStorageBegin(origin, binding));
		var payload = _builder.AppendValue(new MirPatternPayload(origin, local.Type, subject, owner, variant));
		_builder.Append(new MirInitialize(origin, binding, payload));
	}

	private void LowerSwitch(HirSwitch dispatch, HirRegionId scope)
	{
		var subject = LowerPatternSubject(dispatch.Subject, dispatch.SubjectType);
		var target = new JumpTarget(_exitFrames.Count, scope, null);
		var entries = new List<(HirSwitchArm Arm, MirBlockId Entry)>();
		foreach (var arm in dispatch.Arms)
		{
			_builder.AddScope(arm.Body, scope);
			entries.Add((arm, _builder.CreateBlock(arm.Body.Id)));
		}

		var cases = entries.Where(item => item.Arm.VariantOrdinal.HasValue)
			.Select(item => new MirSwitchCase(item.Arm.VariantOrdinal!.Value, _builder.Edge(item.Entry))).ToImmutableArray();
		var defaults = entries.Where(item => item.Arm.VariantOrdinal is null).ToArray();
		if (defaults.Length > 1 || cases.Select(item => item.VariantOrdinal).Distinct().Count() != cases.Length)
			throw Unsupported(dispatch);

		var otherwise = defaults.Length != 0 ? defaults[0].Entry
			: dispatch.TrapUnmatched ? _builder.CreateBlock(scope) : BreakDestination(target);
		_builder.Terminate(new MirSwitch(dispatch.Origin, subject, dispatch.SubjectType, cases, _builder.Edge(otherwise), dispatch.TrapUnmatched));
		if (dispatch.TrapUnmatched)
		{
			_builder.SelectBlock(otherwise);
			_builder.Terminate(new MirTrap(dispatch.Origin, MirTrapKind.UnmatchedEnum));
		}

		_jumpTargets.Add(dispatch.Exit, target);
		foreach (var (arm, entry) in entries)
		{
			_builder.SelectBlock(entry);
			if (arm.Binding is { } binding)
				InitializePattern(binding, arm.Origin, subject, dispatch.SubjectType, arm.VariantOrdinal!.Value);

			LowerRegion(arm.Body);
			if (_builder.Current is not null)
				Goto(arm.Origin, BreakDestination(target), completedScope: arm.Body);
		}

		_jumpTargets.Remove(dispatch.Exit);
		if (target.Break is { } continuation)
			_builder.SelectBlock(continuation);
	}

	/// <summary>
	/// Formatting keeps one sink and streams each evaluated leaf. Tagged
	/// values branch before extraction; neither nested options nor member
	/// formatting are converted to a synthetic concatenated string.
	/// </summary>
	private void LowerConsoleFormat(HirConsoleFormat formatting)
	{
		var value = LowerValue(formatting.Value);
		var sink = CreateFormatSink(formatting.Origin, formatting.Context, null);
		LowerFormatPart(formatting.Origin, sink, value, formatting.Selection);
		if (formatting.Context == FormattingContextKind.ConsoleWriteLine)
			_builder.Append(new MirFormatText(formatting.Origin, sink, "\n"));
	}

	private void LowerFormatterWrite(HirFormatterWrite write)
	{
		var sink = CreateFormatSink(write.Origin, FormattingContextKind.FormatterWrite, write.Receiver);
		foreach (var segment in write.Segments)
		{
			switch (segment)
			{
				case HirFormatterText text:
					_builder.Append(new MirFormatText(write.Origin, sink, text.Text));
					break;

				case HirFormatterValue value:
					LowerFormatPart(write.Origin, sink, LowerValue(value.Value), value.Selection);
					break;

				default:
					throw Unsupported(write);
			}
		}
	}

	private MirFormatSinkId CreateFormatSink(HirOrigin origin, FormattingContextKind context, HirLocalId? receiver)
	{
		return _builder.AppendFormatSink(new MirFormatSink(origin, context, receiver));
	}

	private void LowerFormatPart(HirOrigin origin, MirFormatSinkId sink, MirValueId value, HirFormattingPlan selection)
	{
		if (IsOwned(selection.Type))
			throw new UnsupportedOperation(origin, "Formatting cannot copy owning storage.");

		switch (selection)
		{
			case HirOptionFormatting option:
				{
					var scope = _builder.CurrentScope;
					var some = _builder.CreateBlock(scope);
					var none = _builder.CreateBlock(scope);
					var join = _builder.CreateBlock(scope);
					_builder.Terminate(new MirOptionBranch(origin, value, _builder.Edge(some), _builder.Edge(none)));

					_builder.SelectBlock(some);
					var payload = _builder.AppendValue(new MirOptionPayload(origin, option.Payload.Type, value));
					_builder.Append(new MirFormatText(origin, sink, option.Open));
					LowerFormatPart(origin, sink, payload, option.Payload);
					_builder.Append(new MirFormatText(origin, sink, option.Close));
					Goto(origin, join);

					_builder.SelectBlock(none);
					_builder.Append(new MirFormatText(origin, sink, option.NoneText));
					Goto(origin, join);
					_builder.SelectBlock(join);
					break;
				}

			case HirResultFormatting result:
				{
					var scope = _builder.CurrentScope;
					var ok = _builder.CreateBlock(scope);
					var err = _builder.CreateBlock(scope);
					var join = _builder.CreateBlock(scope);
					_builder.Terminate(new MirResultBranch(origin, value, _builder.Edge(ok), _builder.Edge(err)));

					_builder.SelectBlock(ok);
					var success = _builder.AppendValue(new MirResultPayload(origin, result.Success.Type, value, result.OkOrdinal));
					_builder.Append(new MirFormatText(origin, sink, result.Open));
					LowerFormatPart(origin, sink, success, result.Success);
					_builder.Append(new MirFormatText(origin, sink, result.Close));
					Goto(origin, join);

					_builder.SelectBlock(err);
					var error = _builder.AppendValue(new MirResultPayload(origin, result.Error.Type, value, result.ErrOrdinal));
					_builder.Append(new MirFormatText(origin, sink, result.AlternateOpen));
					LowerFormatPart(origin, sink, error, result.Error);
					_builder.Append(new MirFormatText(origin, sink, result.Close));
					Goto(origin, join);
					_builder.SelectBlock(join);
					break;
				}

			case HirPrimitiveFormatting or HirStringFormatting or HirMemberFormatting:
				_builder.Append(new MirFormatPart(origin, sink, value, selection));
				break;

			default:
				throw new UnsupportedOperation(origin, "Unsupported formatting selection.");
		}
	}

	private void LowerDeclaration(HirDeclaration declaration)
	{
		_builder.Append(new MirStorageBegin(declaration.Origin, declaration.Local));
		if (declaration.Initializer is { } initializer)
		{
			var value = LowerValue(initializer);
			_builder.Append(new MirInitialize(declaration.Origin, declaration.Local, value));
		}
	}

	/// <summary>
	/// Heap object formation reserves the actual backing allocation before
	/// evaluating fields, then initializes those fields in source order.
	/// A heap array evaluates its count first and leaves elements uninitialized.
	/// </summary>
	private void LowerHeapDeclaration(HirHeapDeclaration allocation)
	{
		var local = _source.Locals[allocation.Local.Ordinal];
		_builder.Append(new MirStorageBegin(allocation.Origin, local.Id));
		MirValueId? count = allocation.Kind == HirHeapKind.Array ? LowerValue(allocation.Operand) : null;
		var place = _builder.AppendPlace(new MirHeapReserve(allocation.Origin, local.Type, local.Id, allocation.Kind, allocation.AllocatedType, count));
		if (allocation.Kind == HirHeapKind.Object)
		{
			var structure = (HirStructValue)_source.GetOperation(allocation.Operand);
			foreach (var field in structure.Fields)
			{
				var value = LowerValue(field.Value);
				_builder.Append(new MirHeapInitializeField(allocation.Origin, place, field.FieldOrdinal, value));
			}
		}

		_builder.Append(new MirHeapPublish(allocation.Origin, place));
		_heapReservations[local.Id] = place;
	}

	private bool IsOwned(TypeIdentity type)
	{
		return MirTypeContracts.IsOwned(type, _source.StorageShapes);
	}

	private void LowerDiscard(HirOperationId operand)
	{
		if (_source.GetOperation(operand) is HirOptionalChain chain && chain.Type.Equals(TypeSymbol.Void.Identity))
		{
			LowerOptionalChain(chain);
			return;
		}

		var value = LowerValue(operand);
		var source = (HirValue)_source.GetOperation(operand);
		if (IsOwned(source.Type))
			_builder.Append(new MirDiscardOwner(source.Origin, value));
	}

	private void LowerReplacement(HirOwnedReplace replacement)
	{
		var destination = LowerPlace(replacement.Place);
		if (_source.GetOperation(replacement.Value) is HirCall constructor
			&& constructor.Selection.Receiver?.Source.Kind == HirReceiverKind.ConstructorDestination)
		{
			if (!MirTypeContracts.SupportsCall(constructor.Selection, _source.StorageShapes))
				throw Unsupported(constructor);

			var arguments = LowerArguments(constructor);
			_builder.Append(new MirBeginConstructorReplacement(replacement.Origin, destination, constructor.Selection, arguments,
				replacement.PreviousState, replacement.Cleanup, replacement.Destructor));
			_builder.Append(new MirDestroyOld(replacement.Origin, destination));
			_builder.Append(new MirConstructInto(replacement.Origin, destination, constructor.Selection, arguments));
			_builder.Append(new MirPublishReplacement(replacement.Origin, destination));
			return;
		}

		var staged = LowerValue(replacement.Value);
		Replace(replacement.Origin, destination, staged, replacement.PreviousState, replacement.Cleanup, replacement.Destructor);
	}

	private void Replace(HirOrigin origin, MirPlaceId destination, MirValueId staged, DestinationOwnershipState? state,
		DestinationCleanupPlan cleanup, TypeIdentity? destructor)
	{
		_builder.Append(new MirBeginReplacement(origin, destination, staged, state, cleanup, destructor));
		_builder.Append(new MirDestroyOld(origin, destination));
		_builder.Append(new MirInstallReplacement(origin, destination, staged));
		_builder.Append(new MirPublishReplacement(origin, destination));
	}

	private void LowerUnionStore(HirUnionStore store)
	{
		var projection = (HirUnionPayloadPlace)_source.GetOperation(store.Place);
		var destination = LowerPlace(projection.Receiver);
		var payload = LowerValue(store.Value);

		MirValueInstruction tagged = _source.StorageShapes.GetValueOrDefault(projection.Owner) is HirResultShape
			? new MirResultValue(store.Origin, projection.Owner, projection.VariantOrdinal, payload)
			: new MirTaggedValue(store.Origin, projection.Owner, projection.VariantOrdinal, payload);
		var appended = _builder.AppendValue(tagged);
		if (store.TagAwareCleanup)
			Replace(store.Origin, destination, appended, null, DestinationCleanupPlan.TagAwareUnionCleanup, null);
		else
			_builder.Append(new MirStore(store.Origin, destination, appended));
	}

	/// <summary>
	/// Evaluates the destination once, reads its old value, then evaluates
	/// the right operand and performs the selected primitive operation.
	/// </summary>
	private void LowerCompound(HirCompoundAssignment compound)
	{
		var place = LowerPlace(compound.Place);
		var destination = ((HirPlace)_source.GetOperation(compound.Place)).Type;
		var old = _builder.AppendValue(new MirRead(compound.Origin, destination, place));
		var left = compound.LeftConversion switch
		{
			BinaryNumericConversionKind.None => old,
			BinaryNumericConversionKind.IntegerWidth => _builder.AppendValue(new MirIntegerConvert(compound.Origin, compound.OperationType, destination, old)),
			BinaryNumericConversionKind.FloatToDouble => _builder.AppendValue(new MirFloatingConvert(compound.Origin, compound.OperationType,
				destination, old, compound.LeftConversion)),
			_ => throw Unsupported(compound)
		};

		var right = LowerValue(compound.Right);
		var result = LowerBinary(compound.Origin, compound.OperationType, compound.OperationType, compound.Operator, compound.Builtin,
			left, right, compound.UseUnsignedIntegerSemantics, compound.EdgeChecks);

		if (!destination.Equals(compound.OperationType))
		{
			result = ScalarPrimitiveFacts.IsInteger(destination)
				? _builder.AppendValue(new MirIntegerConvert(compound.Origin, destination, compound.OperationType, result))
				: _builder.AppendValue(new MirScalarUnary(compound.Origin, destination,
					new ResolvedScalarUnary(ScalarUnaryKind.NumericCast, compound.OperationType, destination), result));
		}

		_builder.Append(new MirStore(compound.Origin, place, result));
	}

	private MirValueId LowerMutation(HirMutation mutation)
	{
		var place = LowerPlace(mutation.Place);
		var old = _builder.AppendValue(new MirRead(mutation.Origin, mutation.Type, place));
		var one = _builder.AppendValue(new MirIntegerConstant(mutation.Origin, mutation.Type, 1));
		var increment = mutation.Selection.Kind is ScalarUnaryKind.PrefixIncrement or ScalarUnaryKind.PostfixIncrement;
		var changed = LowerBinary(mutation.Origin, mutation.Type, mutation.Type, increment ? "+" : "-",
			BuiltinBinaryOperatorKind.IntegerArithmetic, old, one, !ScalarPrimitiveFacts.IsSignedInteger(mutation.Type), default);
		_builder.Append(new MirStore(mutation.Origin, place, changed));
		return mutation.Selection.Kind is ScalarUnaryKind.PostfixIncrement or ScalarUnaryKind.PostfixDecrement ? old : changed;
	}

	private MirValueId LowerBinary(HirOrigin origin, TypeIdentity type, TypeIdentity operationType, string spelling,
		BuiltinBinaryOperatorKind builtin, MirValueId left, MirValueId right, bool unsigned, HirIntegerEdgeChecks checks)
	{
		if (checks != default)
		{
			var scope = _builder.CurrentScope;
			var valid = _builder.CreateBlock(scope);
			var invalid = _builder.CreateBlock(scope);
			_builder.Terminate(new MirIntegerBranch(origin, left, right, checks, _builder.Edge(valid), _builder.Edge(invalid)));
			_builder.SelectBlock(invalid);
			_builder.Terminate(new MirTrap(origin, MirTrapKind.IntegerDomain));
			_builder.SelectBlock(valid);
		}

		return _builder.AppendValue(new MirScalarBinary(origin, type, operationType, spelling, builtin, left, right, unsigned) { EdgeChecks = checks });
	}

	private MirValueId LowerUnary(HirUnary unary)
	{
		var operand = LowerValue(unary.Operand);
		if (unary.Selection.Kind == ScalarUnaryKind.NumericCast && ScalarPrimitiveFacts.IsFloating(unary.Selection.OperandType)
			&& ScalarPrimitiveFacts.IsInteger(unary.Type))
		{
			var scope = _builder.CurrentScope;
			var valid = _builder.CreateBlock(scope);
			var invalid = _builder.CreateBlock(scope);
			_builder.Terminate(new MirFloatCastBranch(unary.Origin, operand, unary.Type, _builder.Edge(valid), _builder.Edge(invalid)));
			_builder.SelectBlock(invalid);
			_builder.Terminate(new MirTrap(unary.Origin, MirTrapKind.FloatingIntegerRange));
			_builder.SelectBlock(valid);
		}

		return _builder.AppendValue(new MirScalarUnary(unary.Origin, unary.Type, unary.Selection, operand));
	}

	/// <summary>
	/// Only the selected arm evaluates; a typed parameter receives its
	/// actual value. No default placeholder is introduced at the join.
	/// </summary>
	private MirValueId LowerConditional(HirConditional conditional)
	{
		var condition = LowerValue(conditional.Condition);
		var scope = _builder.CurrentScope;
		var then = _builder.CreateBlock(scope);
		var otherwise = _builder.CreateBlock(scope);
		var join = _builder.CreateBlock(scope);
		_builder.Terminate(new MirBranch(conditional.Origin, condition, _builder.Edge(then), _builder.Edge(otherwise)));

		_builder.SelectBlock(then);
		Goto(conditional.Origin, join, LowerValue(conditional.Then));
		_builder.SelectBlock(otherwise);
		Goto(conditional.Origin, join, LowerValue(conditional.Else));
		_builder.SelectBlock(join);
		return _builder.AppendValue(new MirBlockParameter(conditional.Origin, conditional.Type));
	}

	private MirValueId LowerLogical(HirBinary binary)
	{
		var left = LowerValue(binary.Left);
		var scope = _builder.CurrentScope;
		var right = _builder.CreateBlock(scope);
		var join = _builder.CreateBlock(scope);
		var evaluated = _builder.Edge(right);
		var skipped = _builder.Edge(join) with { Arguments = [left] };
		var and = binary.Builtin == BuiltinBinaryOperatorKind.BooleanLogicalAnd;
		_builder.Terminate(new MirBranch(binary.Origin, left, and ? evaluated : skipped, and ? skipped : evaluated));

		_builder.SelectBlock(right);
		Goto(binary.Origin, join, LowerValue(binary.Right));
		_builder.SelectBlock(join);
		return _builder.AppendValue(new MirBlockParameter(binary.Origin, binary.Type));
	}

	private MirValueId LowerCoalesce(HirCoalesce coalesce)
	{
		var type = ((HirValue)_source.GetOperation(coalesce.Left)).Type;
		if (_source.StorageShapes.GetValueOrDefault(type) is not HirOptionShape shape
			|| shape.IsNpo && coalesce.Mode != CoalesceResultMode.PreserveOptionalOrFallback)
			throw Unsupported(coalesce);

		var option = LowerValue(coalesce.Left);
		var scope = _builder.CurrentScope;
		var some = _builder.CreateBlock(scope);
		var none = _builder.CreateBlock(scope);
		var join = _builder.CreateBlock(scope);
		_builder.Terminate(new MirOptionBranch(coalesce.Origin, option, _builder.Edge(some), _builder.Edge(none)));

		_builder.SelectBlock(some);
		var present = coalesce.Mode == CoalesceResultMode.ExtractPayloadOrFallback
			? _builder.AppendValue(new MirOptionPayload(coalesce.Origin, shape.Payload, option)) : option;
		Goto(coalesce.Origin, join, present);

		_builder.SelectBlock(none);
		if (IsOwned(type))
			_builder.Append(new MirDiscardOwner(coalesce.Origin, option));

		var fallback = LowerValue(coalesce.Right);
		if (coalesce.Mode == CoalesceResultMode.PreserveOptionalOrFallback && coalesce.RightConversion == CoalesceRightConversion.Payload)
			fallback = _builder.AppendValue(new MirTaggedValue(coalesce.Origin, type, shape.SomeOrdinal, fallback));

		Goto(coalesce.Origin, join, fallback);
		_builder.SelectBlock(join);
		return _builder.AppendValue(new MirBlockParameter(coalesce.Origin, coalesce.Type));
	}

	/// <summary>
	/// Only Some extracts a receiver and evaluates member arguments.
	/// Nonvoid chains wrap the selected result once, including an Option
	/// result; void chains join control without a fabricated value.
	/// </summary>
	private MirValueId? LowerOptionalChain(HirOptionalChain chain)
	{
		var receiverType = ((HirValue)_source.GetOperation(chain.Receiver)).Type;
		if (_source.StorageShapes.GetValueOrDefault(receiverType) is not HirOptionShape shape
			|| IsOwned(receiverType))
			throw Unsupported(chain);

		var receiver = LowerValue(chain.Receiver);
		var scope = _builder.CurrentScope;
		var some = _builder.CreateBlock(scope);
		var none = _builder.CreateBlock(scope);
		var join = _builder.CreateBlock(scope);
		_builder.Terminate(new MirOptionBranch(chain.Origin, receiver, _builder.Edge(some), _builder.Edge(none)));

		_builder.SelectBlock(some);
		var payload = _builder.AppendValue(new MirOptionPayload(chain.Origin, shape.Payload, receiver));
		var member = chain.Member switch
		{
			HirOptionalField field => LowerOptionalField(chain, field, shape, payload),
			HirOptionalMethod method => _builder.AppendValue(new MirOptionalInvoke(chain.Origin, chain.MemberType,
				method.Signature, payload, chain.Arguments.Select(LowerValue).ToImmutableArray())),
			HirOptionalDelegate callable => _builder.AppendValue(new MirDelegateInvoke(chain.Origin, chain.MemberType,
				callable.Selection, payload, chain.Arguments.Select(LowerValue).ToImmutableArray(), null)),
			_ => throw Unsupported(chain)
		};

		if (chain.Type.Equals(TypeSymbol.Void.Identity))
		{
			Goto(chain.Origin, join);
			_builder.SelectBlock(none);
			Goto(chain.Origin, join);
			_builder.SelectBlock(join);
			return null;
		}

		if (_source.StorageShapes.GetValueOrDefault(chain.Type) is not HirOptionShape result)
			throw Unsupported(chain);

		var present = _builder.AppendValue(new MirTaggedValue(chain.Origin, chain.Type, result.SomeOrdinal, member));
		Goto(chain.Origin, join, present);
		_builder.SelectBlock(none);
		var absent = _builder.AppendValue(new MirTaggedValue(chain.Origin, chain.Type, result.NoneOrdinal, null));
		Goto(chain.Origin, join, absent);
		_builder.SelectBlock(join);
		return _builder.AppendValue(new MirBlockParameter(chain.Origin, chain.Type));
	}

	/// <summary>
	/// A tagged copyable payload supplies a value projection. An NPO
	/// supplies the original guarded reference, so field access must read
	/// through its actual place rather than copy the referent.
	/// </summary>
	private MirValueId LowerOptionalField(HirOptionalChain chain, HirOptionalField field, HirOptionShape shape, MirValueId payload)
	{
		if (!shape.IsNpo)
			return _builder.AppendValue(new MirValueField(chain.Origin, chain.MemberType, payload, field.Ordinal));

		var reference = (HirReferenceShape)_source.StorageShapes[shape.Payload];
		var receiver = _builder.AppendPlace(new MirDereferenceAddress(chain.Origin, reference.Referent, reference.IsMutable, payload));
		var address = _builder.AppendPlace(new MirFieldAddress(chain.Origin, chain.MemberType, reference.IsMutable, receiver, field.Ordinal));
		return _builder.AppendValue(new MirRead(chain.Origin, chain.MemberType, address));
	}

	private void LowerAssignment(HirAssignment assignment)
	{
		var place = LowerPlace(assignment.Place);
		var value = LowerValue(assignment.Value);
		if (assignment.RebindsReference)
			_builder.Append(new MirRebindReference(assignment.Origin, place, value));
		else
			_builder.Append(new MirStore(assignment.Origin, place, value));
	}

	/// <summary>
	/// A labeled block has a single exit, shared by normal completion
	/// and breaks targeting its bound lexical region.
	/// </summary>
	private void LowerBlock(HirBlock block, HirRegionId scope)
	{
		_builder.AddScope(block.Body, scope, block.IsUnsafe);
		var entry = _builder.CreateBlock(block.Body.Id);
		Goto(block.Origin, entry);
		_builder.SelectBlock(entry);
		var target = new JumpTarget(_exitFrames.Count, scope, null);
		if (block.IsBreakTarget)
			_jumpTargets.Add(block.Body.Id, target);

		LowerRegion(block.Body);
		if (block.IsBreakTarget)
			_jumpTargets.Remove(block.Body.Id);

		if (_builder.Current is not null)
			Goto(block.Origin, BreakDestination(target), completedScope: block.Body);

		if (target.Break is { } continuation)
			_builder.SelectBlock(continuation);
	}

	private void LowerWhile(HirWhile loop, HirRegionId scope)
	{
		_builder.AddScope(loop.Body, scope);
		var test = _builder.CreateBlock(scope);
		var body = _builder.CreateBlock(loop.Body.Id);
		var target = new JumpTarget(_exitFrames.Count, scope, scope) { Continue = test };

		Goto(loop.Origin, test);
		_builder.SelectBlock(test);
		if (_source.GetOperation(loop.Condition) is HirBoolean { Value: true })
		{
			Goto(loop.Origin, body);
		}
		else
		{
			var condition = LowerValue(loop.Condition);
			_builder.Terminate(new MirBranch(loop.Origin, condition, _builder.Edge(body), _builder.Edge(BreakDestination(target))));
		}

		_jumpTargets.Add(loop.Body.Id, target);
		_builder.SelectBlock(body);
		LowerRegion(loop.Body);
		_jumpTargets.Remove(loop.Body.Id);
		if (_builder.Current is not null)
			Goto(loop.Origin, test, completedScope: loop.Body);

		if (target.Break is { } continuation)
			_builder.SelectBlock(continuation);
	}

	/// <summary>
	/// The initializer has a distinct enclosing scope. A continue leaves
	/// the iteration body but preserves initializer storage and reaches
	/// the increment; a break also exits the initializer scope.
	/// </summary>
	private void LowerFor(HirFor loop, HirRegionId scope)
	{
		var initializer = _source.GetOperation(loop.Initializer);
		var local = initializer switch
		{
			HirDeclaration declaration => _source.Locals[declaration.Local.Ordinal],
			HirHeapDeclaration heap => _source.Locals[heap.Local.Ordinal],
			_ => throw Unsupported(initializer)
		};
		var cleanup = local.IsHeapAllocated || IsOwned(local.Type)
			? ImmutableArray.Create(local.Id) : ImmutableArray<HirLocalId>.Empty;
		var initializerRegion = new HirRegion(loop.InitializerScope, loop.Origin, []) { OwnedCleanup = cleanup };
		_builder.AddScope(initializerRegion, scope);
		_builder.AddScope(loop.Body, loop.InitializerScope);
		var initialization = _builder.CreateBlock(loop.InitializerScope);
		var test = _builder.CreateBlock(loop.InitializerScope);
		var body = _builder.CreateBlock(loop.Body.Id);
		var target = new JumpTarget(_exitFrames.Count, scope, loop.InitializerScope);

		Goto(loop.Origin, initialization);
		_builder.SelectBlock(initialization);
		if (initializer is HirHeapDeclaration allocation)
			LowerHeapDeclaration(allocation);
		else
			LowerDeclaration((HirDeclaration)initializer);

		Goto(loop.Origin, test);

		_builder.SelectBlock(test);
		if (_source.GetOperation(loop.Condition) is HirBoolean { Value: true })
		{
			Goto(loop.Origin, body);
		}
		else
		{
			var condition = LowerValue(loop.Condition);
			var exhausted = MarkNormalCompletion(_builder.Edge(BreakDestination(target)), initializerRegion);
			_builder.Terminate(new MirBranch(loop.Origin, condition, _builder.Edge(body), exhausted));
		}

		_jumpTargets.Add(loop.Body.Id, target);
		_builder.SelectBlock(body);
		LowerRegion(loop.Body);
		_jumpTargets.Remove(loop.Body.Id);
		if (_builder.Current is not null)
			Goto(loop.Origin, ContinueDestination(target), completedScope: loop.Body);

		if (target.Continue is { } increment)
		{
			_builder.SelectBlock(increment);
			var operation = _source.GetOperation(loop.Increment);
			switch (operation)
			{
				case HirAssignment assignment:
					LowerAssignment(assignment);
					break;

				case HirCompoundAssignment compound:
					LowerCompound(compound);
					break;

				case HirOwnedReplace replacement:
					LowerReplacement(replacement);
					break;

				case HirUnionStore store:
					LowerUnionStore(store);
					break;

				case HirExpressionStatement statement:
					LowerDiscard(statement.Value);
					break;

				case HirDiscard discard:
					LowerDiscard(discard.Value);
					break;

				default:
					throw Unsupported(operation);
			}

			Goto(loop.Origin, test);
		}

		if (target.Break is { } continuation)
			_builder.SelectBlock(continuation);
	}

	/// <summary>
	/// Captures the selected collection place before entering the loop.
	/// The iterator, when present, has a separate lifetime from each item.
	/// Neither the collection nor the selected receiver is re-evaluated
	/// on a continue or a backedge.
	/// </summary>
	private void LowerForeach(HirForeach loop, HirRegionId parent)
	{
		var source = (HirPlace)_source.GetOperation(loop.Collection);
		var collection = LowerPlace(loop.Collection);
		var collectionType = source.Type;
		var writable = source.IsWritable || source is HirLocalPlace local && _source.Locals[local.Local.Ordinal].AllowsProjectionWrite;
		if (_source.StorageShapes.GetValueOrDefault(collectionType) is HirReferenceShape reference)
		{
			var value = _builder.AppendValue(new MirRead(source.Origin, collectionType, collection));
			collection = _builder.AppendPlace(new MirDereferenceAddress(source.Origin, reference.Referent, reference.IsMutable, value));
			collectionType = reference.Referent;
			writable = reference.IsMutable;
		}

		var cleanup = loop.RequiresIteratorCleanup ? ImmutableArray.Create(loop.Iterator!.Value) : ImmutableArray<HirLocalId>.Empty;
		_builder.AddScope(new HirRegion(loop.LoopScope, loop.Origin, []) { OwnedCleanup = cleanup }, parent);
		_builder.AddScope(loop.Body, loop.LoopScope);
		var entry = _builder.CreateBlock(loop.LoopScope);
		Goto(loop.Origin, entry);
		_builder.SelectBlock(entry);

		if (loop.Selection.Enumerator is { } enumerator)
		{
			LowerStructuralForeach(loop, parent, collection, enumerator);
			return;
		}

		if (_source.StorageShapes.GetValueOrDefault(collectionType) is HirSliceShape slice)
		{
			var value = _builder.AppendValue(new MirRead(loop.Origin, collectionType, collection));
			LowerSliceForeach(loop, parent, value, slice);
			return;
		}

		if (_source.StorageShapes.GetValueOrDefault(collectionType) is not HirArrayShape array
			|| loop.Selection.Extent != array.Extent || IsOwned(array.Element))
			throw Unsupported(loop);

		LowerArrayForeach(loop, parent, collection, writable, array);
	}

	private void LowerArrayForeach(HirForeach loop, HirRegionId parent, MirPlaceId collection, bool writable, HirArrayShape array)
	{
		var test = _builder.CreateBlock(loop.LoopScope);
		var body = _builder.CreateBlock(loop.Body.Id);
		var target = new JumpTarget(_exitFrames.Count, parent, loop.LoopScope);
		var zero = _builder.AppendValue(new MirIntegerConstant(loop.Origin, TypeSymbol.Int.Identity, 0));
		Goto(loop.Origin, test, zero);

		_builder.SelectBlock(test);
		var index = _builder.AppendValue(new MirBlockParameter(loop.Origin, TypeSymbol.Int.Identity));
		_builder.Terminate(new MirArrayIterationBranch(loop.Origin, collection, index, array.Extent,
			_builder.Edge(body), _builder.Edge(BreakDestination(target))));

		_builder.SelectBlock(body);
		_builder.Append(new MirStorageBegin(loop.Origin, loop.Item));
		var element = _builder.AppendPlace(new MirIndexAddress(loop.Origin, array.Element, writable, collection, index, array.Extent));
		var item = loop.Selection.IsReferenceBinding
			? _builder.AppendValue(new MirBorrow(loop.Origin, loop.Selection.Binding, element, true))
			: _builder.AppendValue(new MirRead(loop.Origin, array.Element, element));
		_builder.Append(new MirInitialize(loop.Origin, loop.Item, item));
		LowerIterationBody(loop, target);

		if (target.Continue is { } advance)
		{
			_builder.SelectBlock(advance);
			var one = _builder.AppendValue(new MirIntegerConstant(loop.Origin, TypeSymbol.Int.Identity, 1));
			var next = _builder.AppendValue(new MirScalarBinary(loop.Origin, TypeSymbol.Int.Identity, TypeSymbol.Int.Identity,
				"+", BuiltinBinaryOperatorKind.IntegerArithmetic, index, one, false));
			Goto(loop.Origin, test, next);
		}

		_builder.SelectBlock(target.Break!.Value);
	}

	/// <summary>
	/// Captures the slice descriptor and its dynamic extent once, then
	/// advances the same induction value on every normal or continue edge.
	/// </summary>
	private void LowerSliceForeach(HirForeach loop, HirRegionId parent, MirValueId slice, HirSliceShape shape)
	{
		var length = _builder.AppendValue(new MirSliceLength(loop.Origin, slice));
		var test = _builder.CreateBlock(loop.LoopScope);
		var body = _builder.CreateBlock(loop.Body.Id);
		var target = new JumpTarget(_exitFrames.Count, parent, loop.LoopScope);
		var zero = _builder.AppendValue(new MirIntegerConstant(loop.Origin, TypeSymbol.Int.Identity, 0));
		Goto(loop.Origin, test, zero);

		_builder.SelectBlock(test);
		var index = _builder.AppendValue(new MirBlockParameter(loop.Origin, TypeSymbol.Int.Identity));
		_builder.Terminate(new MirSliceIterationBranch(loop.Origin, slice, index, length,
			_builder.Edge(body), _builder.Edge(BreakDestination(target))));

		_builder.SelectBlock(body);
		_builder.Append(new MirStorageBegin(loop.Origin, loop.Item));
		var element = _builder.AppendPlace(new MirSliceAddress(loop.Origin, shape.Element, slice, index, length));
		var item = loop.Selection.IsReferenceBinding
			? _builder.AppendValue(new MirBorrow(loop.Origin, loop.Selection.Binding, element, true))
			: _builder.AppendValue(new MirRead(loop.Origin, shape.Element, element));
		_builder.Append(new MirInitialize(loop.Origin, loop.Item, item));
		LowerIterationBody(loop, target);
		if (target.Continue is { } advance)
		{
			_builder.SelectBlock(advance);
			var one = _builder.AppendValue(new MirIntegerConstant(loop.Origin, TypeSymbol.Int.Identity, 1));
			var next = _builder.AppendValue(new MirScalarBinary(loop.Origin, TypeSymbol.Int.Identity, TypeSymbol.Int.Identity,
				"+", BuiltinBinaryOperatorKind.IntegerArithmetic, index, one, false));
			Goto(loop.Origin, test, next);
		}

		_builder.SelectBlock(target.Break!.Value);
	}

	private void LowerStructuralForeach(HirForeach loop, HirRegionId parent, MirPlaceId collection, HirEnumeratorSelection selection)
	{
		var iterator = loop.Iterator!.Value;
		_builder.Append(new MirStorageBegin(loop.Origin, iterator));
		var value = _builder.AppendValue(new MirIteratorInvoke(loop.Origin, selection.GetEnumerator.ReturnType, selection,
			MirIteratorPhase.GetEnumerator, collection, iterator));
		_builder.Append(new MirInitialize(loop.Origin, iterator, value));
		var receiver = _builder.AppendPlace(new MirLocalAddress(loop.Origin, selection.GetEnumerator.ReturnType, true, iterator));
		var test = _builder.CreateBlock(loop.LoopScope);
		var body = _builder.CreateBlock(loop.Body.Id);
		var target = new JumpTarget(_exitFrames.Count, parent, loop.LoopScope) { Continue = test };

		Goto(loop.Origin, test);
		_builder.SelectBlock(test);
		var condition = _builder.AppendValue(new MirIteratorInvoke(loop.Origin, TypeSymbol.Bool.Identity, selection,
			MirIteratorPhase.MoveNext, receiver, iterator));
		_builder.Terminate(new MirBranch(loop.Origin, condition, _builder.Edge(body), _builder.Edge(BreakDestination(target))));

		_builder.SelectBlock(body);
		_builder.Append(new MirStorageBegin(loop.Origin, loop.Item));
		var item = _builder.AppendValue(new MirIteratorInvoke(loop.Origin, selection.Current.ReturnType, selection,
			MirIteratorPhase.Current, receiver, iterator));
		if (loop.Selection.CurrentReturnsReference)
		{
			var reference = (HirReferenceShape)_source.StorageShapes[selection.Current.ReturnType];
			if (!loop.Selection.IsReferenceBinding)
			{
				var address = _builder.AppendPlace(new MirDereferenceAddress(loop.Origin, reference.Referent, reference.IsMutable, item));
				item = _builder.AppendValue(new MirRead(loop.Origin, reference.Referent, address));
			}
			else if (!selection.Current.ReturnType.Equals(loop.Selection.Binding))
			{
				item = _builder.AppendValue(new MirQualifyReference(loop.Origin, loop.Selection.Binding, selection.Current.ReturnType, item));
			}
		}

		_builder.Append(new MirInitialize(loop.Origin, loop.Item, item));
		LowerIterationBody(loop, target);
		_builder.SelectBlock(target.Break!.Value);
	}

	private void LowerIterationBody(HirForeach loop, JumpTarget target)
	{
		_jumpTargets.Add(loop.Body.Id, target);
		LowerRegion(loop.Body);
		_jumpTargets.Remove(loop.Body.Id);
		if (_builder.Current is not null)
			Goto(loop.Origin, ContinueDestination(target), completedScope: loop.Body);
	}

	private void LowerJump(HirJump jump)
	{
		if (_cleanupDepth != 0 || !_jumpTargets.TryGetValue(jump.Target, out var target)
			|| jump.IsContinue && target.ContinueScope is null)
			throw Unsupported(jump);

		var actions = _exitFrames.Skip(target.FrameDepth).Reverse().SelectMany(frame => frame.Actions.AsEnumerable().Reverse()).ToArray();
		RouteThroughCleanups(actions, jump.Origin, null, null, jump.Id);
		if (_builder.Current is not null)
		{
			var destination = jump.IsContinue ? ContinueDestination(target) : BreakDestination(target);
			_builder.Terminate(new MirGoto(jump.Origin, _builder.Edge(destination))
			{
				SourceJump = jump.Id
			});
		}
	}

	private MirBlockId BreakDestination(JumpTarget target)
	{
		return target.Break ??= _builder.CreateBlock(target.BreakScope);
	}

	private MirBlockId ContinueDestination(JumpTarget target)
	{
		return target.Continue ??= _builder.CreateBlock(target.ContinueScope!.Value);
	}

	/// <summary>
	/// The operand is evaluated once. Only the Err successor evaluates the
	/// fallback, and the continuation receives one explicit typed value.
	/// </summary>
	private MirValueId LowerCatchValue(HirCatchValue catcher)
	{
		if (_source.GetOperation(catcher.Operand) is not HirValue operand
			|| _source.StorageShapes.GetValueOrDefault(operand.Type) is not HirResultShape shape
			|| !MirTypeContracts.SupportsValue(shape.Type, _source.StorageShapes))
			throw Unsupported(catcher);

		var result = LowerValue(catcher.Operand);
		var scope = _builder.CurrentScope;
		var ok = _builder.CreateBlock(scope);
		if (catcher.Handler is { } handler)
			_builder.AddScope(handler, scope);

		var err = _builder.CreateBlock(catcher.Handler?.Id ?? scope);
		var join = _builder.CreateBlock(scope);
		_builder.Terminate(new MirResultBranch(catcher.Origin, result, _builder.Edge(ok), _builder.Edge(err)));

		_builder.SelectBlock(ok);
		var payload = _builder.AppendValue(new MirResultPayload(catcher.Origin, catcher.Type, result, shape.Ok.Ordinal));
		Goto(catcher.Origin, join, payload);

		_builder.SelectBlock(err);
		if (catcher.Handler is { } recovery && catcher.ErrorBinding is { } binding)
		{
			var error = _builder.AppendValue(new MirResultPayload(catcher.Origin, shape.Err.Payload, result, shape.Err.Ordinal));
			_builder.Append(new MirStorageBegin(catcher.Origin, binding));
			_builder.Append(new MirInitialize(catcher.Origin, binding, error));
			var fallback = LowerRegion(recovery, result: catcher.Fallback);
			if (_builder.Current is not null)
				Goto(catcher.Origin, join, fallback ?? throw Unsupported(catcher));
		}
		else
		{
			if (IsOwned(shape.Type))
				_builder.Append(new MirDiscardOwner(catcher.Origin, result));

			var fallback = LowerValue(catcher.Fallback);
			Goto(catcher.Origin, join, fallback);
		}

		_builder.SelectBlock(join);
		return _builder.AppendValue(new MirBlockParameter(catcher.Origin, catcher.Type));
	}

	/// <summary>
	/// A discarded Result takes the actual Err edge into a lexical handler.
	/// An owned success is consumed without extracting an unused Ok payload.
	/// An unbound owned error is consumed before the fallback runs.
	/// </summary>
	private void LowerCatchDiscard(HirCatchDiscard catcher)
	{
		var operand = (HirValue)_source.GetOperation(catcher.Operand);
		if (_source.StorageShapes.GetValueOrDefault(operand.Type) is not HirResultShape shape
			|| !MirTypeContracts.SupportsValue(shape.Type, _source.StorageShapes))
			throw Unsupported(catcher);

		var result = LowerValue(catcher.Operand);
		var scope = _builder.CurrentScope;
		var owned = IsOwned(shape.Type);
		_builder.AddScope(catcher.Handler, scope);
		var err = _builder.CreateBlock(catcher.Handler.Id);
		var join = _builder.CreateBlock(scope);
		var ok = owned ? _builder.CreateBlock(scope) : join;
		_builder.Terminate(new MirResultBranch(catcher.Origin, result, _builder.Edge(ok), _builder.Edge(err)));

		if (owned)
		{
			_builder.SelectBlock(ok);
			_builder.Append(new MirDiscardOwner(catcher.Origin, result));
			Goto(catcher.Origin, join);
		}

		_builder.SelectBlock(err);
		if (catcher.ErrorBinding is { } binding)
		{
			var error = _builder.AppendValue(new MirResultPayload(catcher.Origin, shape.Err.Payload, result, shape.Err.Ordinal));
			_builder.Append(new MirStorageBegin(catcher.Origin, binding));
			_builder.Append(new MirInitialize(catcher.Origin, binding, error));
		}
		else if (owned)
		{
			_builder.Append(new MirDiscardOwner(catcher.Origin, result));
		}

		LowerRegion(catcher.Handler);
		if (_builder.Current is not null)
			Goto(catcher.Origin, join);

		_builder.SelectBlock(join);
	}

	/// <summary>
	/// Checked failures leave the success scope before nominal catch
	/// dispatch. Raw steps transport the complete Result without a branch.
	/// </summary>
	private void LowerTryStep(HirTryStep step, TryFrame attempt)
	{
		if (!MirTypeContracts.SupportsValue(step.Selection.Shape.Type, _source.StorageShapes))
			throw Unsupported(step);

		// The destination recipe is captured before the selected invocation.
		// On Err its storage remains unchanged; no replacement is begun.
		MirPlaceId? destination = step.Place is { } place ? LowerPlace(place) : null;
		var result = LowerValue(step.Call);
		if (step.Selection.Disposition == HirResultDisposition.Raw)
		{
			InstallStep(step, result, destination);
			return;
		}

		var shape = step.Selection.Shape;
		var scope = _builder.CurrentScope;
		var ok = _builder.CreateBlock(scope);
		var err = _builder.CreateBlock(scope);
		_builder.Terminate(new MirResultBranch(step.Origin, result, _builder.Edge(ok), _builder.Edge(err)));

		_builder.SelectBlock(err);
		var error = _builder.AppendValue(new MirResultPayload(step.Origin, shape.Err.Payload, result, shape.Err.Ordinal));
		var actions = _exitFrames[^1].Actions.AsEnumerable().Reverse().ToArray();
		if (!actions.Select(action => action.Plan.Registration).SequenceEqual(step.ErrorDefers.Select(id => (HirOperationId?)id))
			|| !actions.Select(action => action.Region.Origin).SequenceEqual(step.Selection.ErrorCleanup))
			throw Unsupported(step);

		var staged = RouteThroughCleanups(actions, step.Origin, error, shape.Err.Payload);
		if (_builder.Current is not null)
		{
			var edge = _builder.Edge(attempt.Dispatch[shape.Err.Payload]);
			if (staged is { } argument)
				edge = edge with { Arguments = [argument] };

			_builder.Terminate(new MirGoto(step.Origin, edge) { SourceError = step.Id });
		}

		_builder.SelectBlock(ok);
		if (step.Selection.Disposition == HirResultDisposition.CheckedValue)
		{
			var payload = _builder.AppendValue(new MirResultPayload(step.Origin, shape.Ok.Payload, result, shape.Ok.Ordinal));
			InstallStep(step, payload, destination);
		}
		else if (IsOwned(shape.Type))
		{
			_builder.Append(new MirDiscardOwner(step.Origin, result));
		}
	}

	private void InstallStep(HirTryStep step, MirValueId value, MirPlaceId? captured)
	{
		if (step.Local is { } local)
		{
			_builder.Append(new MirStorageBegin(step.Origin, local));
			_builder.Append(new MirInitialize(step.Origin, local, value));
		}
		else if (step.Place is { } destination && captured is { } place)
		{
			var target = (HirPlace)_source.GetOperation(destination);
			if (IsOwned(target.Type))
			{
				var shape = _source.StorageShapes.GetValueOrDefault(target.Type);
				var cleanup = shape is HirOptionShape or HirResultShape or HirUnionShape
					? DestinationCleanupPlan.TagAwareUnionCleanup : DestinationCleanupPlan.ConditionalProjectionAware;
				Replace(step.Origin, place, value, null, cleanup, (shape as HirStructShape)?.Destructor);
			}
			else
			{
				_builder.Append(new MirStore(step.Origin, place, value));
			}
		}
		else
		{
			throw Unsupported(step);
		}
	}

	/// <summary>
	/// One dispatch block per nominal error type receives the actual Err
	/// payload from any checked step of that type. Handlers are lowered
	/// once in their own scopes; unmatched enum values continue normally.
	/// </summary>
	private void LowerTry(HirTry attempt, HirRegionId scope)
	{
		var control = attempt.ControlScope;
		_builder.AddScope(control, attempt.Origin, scope);
		_builder.AddScope(attempt.Body, control);
		var controlEntry = _builder.CreateBlock(control);
		var entry = _builder.CreateBlock(attempt.Body.Id);
		var dispatch = attempt.ErrorAlternatives.ToDictionary(error => error, _ => _builder.CreateBlock(control));
		var handlers = new Dictionary<HirRegionId, MirBlockId>();
		foreach (var handler in attempt.Catches)
		{
			_builder.AddScope(handler.Body, control);
			handlers.Add(handler.Body.Id, _builder.CreateBlock(handler.Body.Id));
		}

		var exits = new List<MirBlockId>();
		var finallyFrame = new ExitFrame(control);
		if (attempt.Finally is { } finallyRegion)
			finallyFrame.Actions.Add(CreateCleanup(finallyRegion, control, null, finallyRegion.Origin));

		_exitFrames.Add(finallyFrame);

		Goto(attempt.Origin, controlEntry);
		_builder.SelectBlock(controlEntry);
		if (finallyFrame.Actions.Count != 0)
			_builder.Append(new MirFinallyActivate(attempt.Origin, finallyFrame.Actions[0].Plan.Scope));

		Goto(attempt.Origin, entry);
		_builder.SelectBlock(entry);
		LowerRegion(attempt.Body, new TryFrame(dispatch));
		RecordExit(attempt.Body);

		foreach (var errorType in attempt.ErrorAlternatives)
		{
			_builder.SelectBlock(dispatch[errorType]);
			var error = _builder.AppendValue(new MirBlockParameter(attempt.Origin, errorType));
			foreach (var handler in attempt.Catches)
			{
				var pattern = handler.Pattern;
				if (pattern.Error is not null && !pattern.Error.Equals(errorType))
					continue;

				var target = handlers[handler.Body.Id];
				var edge = _builder.Edge(target);
				if (handler.Binding is not null)
					edge = edge with { Arguments = [error] };

				if (pattern.VariantOrdinal is { } variant)
				{
					var test = _builder.AppendValue(new MirEnumTest(pattern.Origin, error, variant));
					var next = _builder.CreateBlock(control);
					_builder.Terminate(new MirBranch(pattern.Origin, test, edge, _builder.Edge(next)));
					_builder.SelectBlock(next);
				}
				else
				{
					// An unbound checked error has no extended handler lifetime.
					// Consume the staged owner after the success-region cleanups,
					// before entering the selected handler's lexical scope.
					if (handler.Binding is null && IsOwned(errorType))
						_builder.Append(new MirDiscardOwner(pattern.Origin, error));

					_builder.Terminate(new MirGoto(pattern.Origin, edge));
					break;
				}
			}

			RecordExit();
		}

		foreach (var handler in attempt.Catches)
		{
			_builder.SelectBlock(handlers[handler.Body.Id]);
			if (handler.Binding is { } binding)
			{
				var value = _builder.AppendValue(new MirBlockParameter(handler.Pattern.Origin, _source.Locals[binding.Ordinal].Type));
				_builder.Append(new MirStorageBegin(handler.Pattern.Origin, binding));
				_builder.Append(new MirInitialize(handler.Pattern.Origin, binding, value));
			}

			LowerRegion(handler.Body);
			RecordExit(handler.Body);
		}

		_exitFrames.RemoveAt(_exitFrames.Count - 1);
		if (finallyFrame.Actions.Count != 0)
		{
			var cleanup = finallyFrame.Actions[0];
			var continuations = new List<MirBlockId>();
			foreach (var exit in exits)
			{
				_builder.SelectBlock(exit);
				RouteThroughCleanups(finallyFrame.Actions, attempt.Origin, null, null);
				if (_builder.Current is { } continuation)
					continuations.Add(continuation);
			}

			exits = continuations;
			FinishCleanup(cleanup);
		}

		if (exits.Count == 0)
			return;

		var join = _builder.CreateBlock(scope);
		foreach (var exit in exits)
		{
			_builder.SelectBlock(exit);
			Goto(attempt.Origin, join);
		}

		_builder.SelectBlock(join);

		void RecordExit(HirRegion? region = null)
		{
			if (_builder.Current is not { } block)
				return;

			// The compatibility source executes the success/handler block
			// cleanup before entering dispatch or finally. Retain that exact
			// lexical completion even when the control scope also exits.
			if (region is not null && _builder.CurrentScope == region.Id
				&& region.OwnedCleanup.Any(local => _source.Locals[local.Ordinal].IsHeapAllocated))
			{
				var continuation = _builder.CreateBlock(control);
				Goto(region.Origin, continuation, completedScope: region);
				_builder.SelectBlock(continuation);
				block = continuation;
			}

			exits.Add(block);
		}
	}

	private void Goto(HirOrigin origin, MirBlockId target, MirValueId? value = null, HirRegion? completedScope = null, MirCleanupBoundary? boundary = null)
	{
		var edge = _builder.Edge(target);
		if (value is { } argument)
			edge = edge with { Arguments = [argument] };

		if (completedScope is not null)
			edge = MarkNormalCompletion(edge, completedScope);

		_builder.Terminate(new MirGoto(origin, edge with { CleanupBoundary = boundary }));
	}

	/// <summary>
	/// A source block completion may consume only the backing obligations
	/// of its own activation. Multi-scope or routed exits need their own
	/// mapping and cannot be treated as this direct completion.
	/// </summary>
	private MirEdge MarkNormalCompletion(MirEdge edge, HirRegion scope)
	{
		if (edge.ExitedScopes.Length == 1 && edge.ExitedScopes[0] == scope.Id
			&& scope.OwnedCleanup.Any(local => _source.Locals[local.Ordinal].IsHeapAllocated))
			return edge with { CompletedScope = scope.Id };

		return edge;
	}

	/// <summary>
	/// Scalar captures in a cleanup body access the actual invocation
	/// snapshot, not the local that was used to form the registration.
	/// Other locals retain the ordinary lexical storage representation.
	/// </summary>
	private MirPlaceId LowerLocalAddress(HirOrigin origin, TypeIdentity type, bool writable, HirLocalId local)
	{
		if (_activeDefer is { } defer && defer.Captures.Contains(local) && ScalarPrimitiveFacts.IsScalar(type))
		{
			if (writable)
				throw new UnsupportedOperation(origin, "A defer snapshot is readonly.");

			return _builder.AppendPlace(new MirDeferCaptureAddress(origin, type, defer.Action.Id, local));
		}

		return _builder.AppendPlace(new MirLocalAddress(origin, type, writable, local));
	}

	private MirPlaceId LowerPlace(HirOperationId id)
	{
		var operation = _source.GetOperation(id);
		if (operation is HirLocalPlace local)
			return LowerLocalAddress(local.Origin, local.Type, local.IsWritable, local.Local);

		if (operation is HirDereferencePlace dereference)
			return _builder.AppendPlace(new MirDereferenceAddress(dereference.Origin, dereference.Type, dereference.IsWritable,
				LowerValue(dereference.Reference)));

		if (operation is HirFieldPlace field)
		{
			var receiver = LowerPlace(field.Receiver);
			return _builder.AppendPlace(new MirFieldAddress(field.Origin, field.Type, field.IsWritable, receiver, field.FieldOrdinal));
		}

		if (operation is HirUnionPayloadPlace payload)
		{
			var receiver = LowerPlace(payload.Receiver);
			return _builder.AppendPlace(new MirPayloadAddress(payload.Origin, payload.Type, payload.IsWritable, receiver, payload.VariantOrdinal));
		}

		if (operation is HirIndexPlace index)
		{
			var receiver = LowerPlace(index.Receiver);
			var subscript = LowerValue(index.Index);
			if (_source.GetOperation(index.Index) is not HirInteger literal || literal.Value >= (ulong)index.Extent)
				GuardBounds(index.Origin, subscript, index.Extent);

			return _builder.AppendPlace(new MirIndexAddress(index.Origin, index.Type, index.IsWritable, receiver, subscript, index.Extent));
		}

		if (operation is HirSliceIndexPlace sliceIndex)
		{
			var slice = LowerValue(sliceIndex.Slice);
			var sliceSubscript = LowerValue(sliceIndex.Index);
			var length = _builder.AppendValue(new MirSliceLength(sliceIndex.Origin, slice));
			var scope = _builder.CurrentScope;
			var valid = _builder.CreateBlock(scope);
			var invalid = _builder.CreateBlock(scope);
			_builder.Terminate(new MirSliceBoundsBranch(sliceIndex.Origin, slice, sliceSubscript, length, _builder.Edge(valid), _builder.Edge(invalid)));
			_builder.SelectBlock(invalid);
			_builder.Terminate(new MirTrap(sliceIndex.Origin, MirTrapKind.Bounds));
			_builder.SelectBlock(valid);
			return _builder.AppendPlace(new MirSliceAddress(sliceIndex.Origin, sliceIndex.Type, slice, sliceSubscript, length));
		}

		if (operation is HirRawDereferencePlace rawDereference)
			return _builder.AppendPlace(new MirRawDereference(rawDereference.Origin, rawDereference.Type, LowerValue(rawDereference.Pointer)));

		if (operation is HirRawIndexPlace rawIndex)
			return _builder.AppendPlace(new MirRawIndex(rawIndex.Origin, rawIndex.Type, LowerValue(rawIndex.Pointer), LowerValue(rawIndex.Index)));

		if (operation is HirRawUnionFieldPlace rawField)
			return _builder.AppendPlace(new MirRawUnionAddress(rawField.Origin, rawField.Type, rawField.IsWritable, LowerPlace(rawField.Receiver), rawField.FieldOrdinal));

		if (operation is HirGlobalPlace global && _source.GlobalStorage.ContainsKey(global.Global)
			&& MirTypeContracts.SupportsValue(global.Type, _source.StorageShapes))
			return _builder.AppendPlace(new MirGlobalAddress(global.Origin, global.Type, global.IsWritable, global.Global));

		throw Unsupported(operation);
	}

	/// <summary>
	/// Bounds failure is an explicit terminating edge. The success block
	/// retains the same captured index, never a second evaluation.
	/// </summary>
	private void GuardBounds(HirOrigin origin, MirValueId index, int extent)
	{
		var scope = _builder.CurrentScope;
		var valid = _builder.CreateBlock(scope);
		var invalid = _builder.CreateBlock(scope);
		_builder.Terminate(new MirBoundsBranch(origin, index, extent, _builder.Edge(valid), _builder.Edge(invalid)));
		_builder.SelectBlock(invalid);
		_builder.Terminate(new MirTrap(origin, MirTrapKind.Bounds));
		_builder.SelectBlock(valid);
	}

	private void GuardLive(HirOrigin origin, MirPlaceId place)
	{
		var scope = _builder.CurrentScope;
		var live = _builder.CreateBlock(scope);
		var unavailable = _builder.CreateBlock(scope);
		_builder.Terminate(new MirLiveBranch(origin, place, _builder.Edge(live), _builder.Edge(unavailable)));
		_builder.SelectBlock(unavailable);
		_builder.Terminate(new MirTrap(origin, MirTrapKind.UnavailableOwner));
		_builder.SelectBlock(live);
	}

	private MirValueId LowerValue(HirOperationId id)
	{
		var operation = _source.GetOperation(id);
		switch (operation)
		{
			case HirTypeDescriptor descriptor:
				return _builder.AppendValue(new MirTypeDescriptor(descriptor.Origin, descriptor.Type, descriptor.Subject, descriptor.Name, descriptor.NameId));

			case HirEnumUnary unary:
				return _builder.AppendValue(new MirEnumUnary(unary.Origin, unary.Type, unary.Kind, unary.Enum, unary.SourceType, LowerValue(unary.Operand), unary.Mask));

			case HirString literal:
				return _builder.AppendValue(new MirStringConstant(literal.Origin, literal.Type, literal.Value));

			case HirStringView view:
				return _builder.AppendValue(new MirStringView(view.Origin, view.Type, LowerPlace(view.Storage), view.Kind));

			case HirStringComparison comparison:
				return _builder.AppendValue(new MirStringComparison(comparison.Origin, comparison.Operator, LowerValue(comparison.Left), LowerValue(comparison.Right)));

			case HirRawNull literal:
				return _builder.AppendValue(new MirRawNull(literal.Origin, literal.Type));

			case HirRawAddress address:
				return _builder.AppendValue(new MirRawAddress(address.Origin, address.Type, LowerPlace(address.Place)));

			case HirRawCast cast:
				return _builder.AppendValue(new MirRawCast(cast.Origin, cast.Type, cast.SourceType, LowerValue(cast.Operand), cast.Kind));

			case HirRawBinary binary:
				return _builder.AppendValue(new MirRawBinary(binary.Origin, binary.Type, binary.PointerType, binary.Operator,
					binary.Builtin, LowerValue(binary.Left), LowerValue(binary.Right)));

			case HirRawUnionValue union:
				return _builder.AppendValue(new MirRawUnionValue(union.Origin, union.Type, union.FieldOrdinal, LowerValue(union.Value)));

			case HirFunctionDelegate function:
				return _builder.AppendValue(new MirFunctionDelegate(function.Origin, function.Type, function.Target, LowerGenerated(function.Thunk, function)));

			case HirBoundMethodDelegate method:
				return _builder.AppendValue(new MirBoundMethodDelegate(method.Origin, method.Type, method.Target,
					LowerValue(method.ReceiverBorrow), LowerGenerated(method.Thunk, method)));

			case HirLambda lambda:
				return _builder.AppendValue(new MirLambda(lambda.Origin, lambda.Type, LowerGenerated(lambda.Implementation, lambda),
					lambda.Captures.Select(LowerValue).ToImmutableArray()));

			case HirNativeFunctionAddress address:
				return _builder.AppendValue(new MirNativeFunctionAddress(address.Origin, address.Type, address.Target, address.Abi));

			case HirInlineAsm assembly:
				{
					var operands = assembly.Operands.Select(operand => new MirAsmOperand(operand.Name, operand.Constraint, operand.Type,
						operand.Input is { } input ? LowerValue(input) : null, operand.Output)).ToImmutableArray();
					return _builder.AppendValue(new MirInlineAsm(assembly.Origin, assembly.Type, assembly.Template, operands, assembly.Clobbers, assembly.Options));
				}

			case HirInteger literal:
				return _builder.AppendValue(new MirIntegerConstant(literal.Origin, literal.Type, literal.Value));

			case HirLayoutConstant layout:
				return _builder.AppendValue(new MirIntegerConstant(layout.Origin, layout.Type, layout.Value));

			case HirBoolean literal:
				return _builder.AppendValue(new MirBooleanConstant(literal.Origin, literal.Type, literal.Value));

			case HirFloating literal:
				return _builder.AppendValue(new MirFloatingConstant(literal.Origin, literal.Type, literal.Bits));

			case HirCharacter literal:
				return _builder.AppendValue(new MirCharacterConstant(literal.Origin, literal.Type, literal.Value));

			case HirDefault argument:
				return _builder.AppendValue(new MirDefaultConstant(argument.Origin, argument.Type, argument.Value));

			case HirFormDefault formation:
				return _builder.AppendValue(new MirFormDefault(formation.Origin, formation.Type, formation.Formation));

			case HirLocalReference local:
				{
					var storage = _source.Locals[local.Local.Ordinal];
					var place = LowerLocalAddress(local.Origin, local.Type, storage.IsMutable, local.Local);
					return _builder.AppendValue(new MirRead(local.Origin, local.Type, place));
				}

			case HirLoad load:
				return _builder.AppendValue(new MirRead(load.Origin, load.Type, LowerPlace(load.Place)));

			case HirSliceFromArray view:
				return _builder.AppendValue(new MirSliceView(view.Origin, view.Type, LowerPlace(view.Array), view.Extent));

			case HirSliceLength length:
				return _builder.AppendValue(new MirSliceLength(length.Origin, LowerValue(length.Slice)));

			case HirBorrow borrow:
				{
					var place = LowerPlace(borrow.Place);
					if (_source.GetOperation(borrow.Place) is HirIndexPlace index && IsOwned(index.Type)
						&& (borrow.CapturesIndex || _source.GetOperation(index.Index) is not HirInteger))
						GuardLive(borrow.Origin, place);

					if (!borrow.CapturesIndex)
						return _builder.AppendValue(new MirBorrow(borrow.Origin, borrow.Type, place, borrow.IsMutable));

					var conflicts = ImmutableArray.CreateBuilder<MirValueId>();
					foreach (var prior in borrow.ConflictingLoans)
					{
						if (!_capturedLoans.TryGetValue(prior, out var captured))
							throw Unsupported(borrow);

						conflicts.Add(captured);
					}

					var selected = conflicts.ToImmutable();
					if (!selected.IsEmpty)
					{
						var scope = _builder.CurrentScope;
						var disjoint = _builder.CreateBlock(scope);
						var conflict = _builder.CreateBlock(scope);
						_builder.Terminate(new MirIndexConflictBranch(borrow.Origin, place, borrow.IsMutable, selected,
							_builder.Edge(disjoint), _builder.Edge(conflict)));
						_builder.SelectBlock(conflict);
						_builder.Terminate(new MirTrap(borrow.Origin, MirTrapKind.IndexConflict));
						_builder.SelectBlock(disjoint);
					}

					var loan = _builder.AppendValue(new MirBorrow(borrow.Origin, borrow.Type, place, borrow.IsMutable)
					{
						CapturesIndex = true,
						ConflictingLoans = selected
					});
					_capturedLoans.Add(borrow.Id, loan);
					return loan;
				}

			case HirReferenceQualification qualification:
				return _builder.AppendValue(new MirQualifyReference(qualification.Origin, qualification.Type, qualification.SourceType,
					LowerValue(qualification.Operand)));

			case HirOwnedMove move:
				{
					var place = LowerPlace(move.Place);
					if (move.RuntimeSelected)
						GuardLive(move.Origin, place);

					return _builder.AppendValue(new MirStageMove(move.Origin, move.Type, place, move.RuntimeSelected) { ArrayState = move.ArrayState });
				}

			case HirIsLive query:
				{
					var local = _source.Locals[query.Array.Ordinal];
					var array = _builder.AppendPlace(new MirLocalAddress(query.Origin, local.Type, local.IsMutable, local.Id));
					var index = LowerValue(query.Index);
					return _builder.AppendValue(new MirIsLive(query.Origin, array, index, query.Extent));
				}

			case HirStructValue structure:
				{
					var fields = structure.Fields.Select(field => new MirFieldValue(field.FieldOrdinal, LowerValue(field.Value))).ToImmutableArray();
					return _builder.AppendValue(new MirStructValue(structure.Origin, structure.Type, fields));
				}

			case HirArrayReplication replication:
				{
					var elements = ImmutableArray.CreateBuilder<MirValueId>(replication.Extent);
					for (var index = 0; index < replication.Extent; index++)
					{
						elements.Add(LowerValue(replication.Element));
					}

					return _builder.AppendValue(new MirArrayValue(replication.Origin, replication.Type, elements.MoveToImmutable()));
				}

			case HirArrayValue array:
				{
					var elements = array.Elements.Select(LowerValue).ToImmutableArray();
					return _builder.AppendValue(new MirArrayValue(array.Origin, array.Type, elements));
				}

			case HirOptionValue option:
				return _builder.AppendValue(new MirTaggedValue(option.Origin, option.Type, option.VariantOrdinal,
					option.Payload is { } optionPayload ? LowerValue(optionPayload) : null));

			case HirUnionValue union:
				return _builder.AppendValue(new MirTaggedValue(union.Origin, union.Type, union.VariantOrdinal,
					union.Payload is { } unionPayload ? LowerValue(unionPayload) : null));

			case HirIntegerConversion conversion:
				return _builder.AppendValue(new MirIntegerConvert(conversion.Origin, conversion.Type, conversion.SourceType, LowerValue(conversion.Operand)));

			case HirFloatingConversion conversion:
				return _builder.AppendValue(new MirFloatingConvert(conversion.Origin, conversion.Type, conversion.SourceType,
					LowerValue(conversion.Operand), conversion.Kind));

			case HirUnary unary:
				return LowerUnary(unary);

			case HirUserUnary unary:
				return LowerUserOperator(unary.Origin, unary.Signature, unary.Operand);

			case HirUserBinary binary:
				return LowerUserOperator(binary.Origin, binary.Signature, binary.Left, binary.Right);

			case HirMutation mutation:
				return LowerMutation(mutation);

			case HirConditional conditional:
				return LowerConditional(conditional);

			case HirCoalesce coalesce:
				return LowerCoalesce(coalesce);

			case HirVariantTest test:
				return _builder.AppendValue(new MirVariantTest(test.Origin, LowerPatternSubject(test.Operand, test.Union), test.VariantOrdinal));

			case HirOptionalChain chain when !chain.Type.Equals(TypeSymbol.Void.Identity):
				return LowerOptionalChain(chain)!.Value;

			case HirBinary binary when binary.Builtin is BuiltinBinaryOperatorKind.BooleanLogicalAnd or BuiltinBinaryOperatorKind.BooleanLogicalOr:
				return LowerLogical(binary);

			case HirBinary binary when binary.Builtin is BuiltinBinaryOperatorKind.EnumComparison or BuiltinBinaryOperatorKind.FlagsBitwise:
				return _builder.AppendValue(new MirEnumBinary(binary.Origin, binary.Type, binary.OperationType, binary.Operator, binary.Builtin,
					LowerValue(binary.Left), LowerValue(binary.Right)));

			case HirBinary binary when ScalarPrimitiveFacts.IsScalar(binary.OperationType):
				{
					var left = LowerValue(binary.Left);
					var right = LowerValue(binary.Right);
					return LowerBinary(binary.Origin, binary.Type, binary.OperationType, binary.Operator, binary.Builtin,
						left, right, binary.UseUnsignedIntegerSemantics, binary.EdgeChecks);
				}

			case HirEnumValue enumeration:
				return _builder.AppendValue(new MirEnumConstant(enumeration.Origin, enumeration.Type, enumeration.VariantOrdinal));

			case HirResultValue result:
				{
					if (!MirTypeContracts.SupportsValue(result.Type, _source.StorageShapes))
						throw Unsupported(result);

					MirValueId? payload = result.Payload is { } operand ? LowerValue(operand) : null;
					return _builder.AppendValue(new MirResultValue(result.Origin, result.Type, result.VariantOrdinal, payload));
				}

			case HirCatchValue catcher:
				return LowerCatchValue(catcher);

			case HirCall call when call.Selection.Intrinsic is { } intrinsic && intrinsic.Matches(call.Selection):
				return _builder.AppendValue(new MirIntrinsic(call.Origin, call.Type, call.Selection, LowerArguments(call)));

			case HirCall call when MirTypeContracts.SupportsDelegateCall(call.Selection, _source.StorageShapes) && call.DelegateValue is { } callable:
				return _builder.AppendValue(new MirDelegateInvoke(call.Origin, call.Type, call.Selection, LowerValue(callable),
					LowerArguments(call), call.NativeAbi));

			case HirCall call when MirTypeContracts.SupportsNativeCall(call.Selection, _source.StorageShapes) && call.NativeAbi is { } abi:
				return _builder.AppendValue(new MirNativeInvoke(call.Origin, call.Type, call.Selection, abi, LowerArguments(call), call.VariadicConversions));

			case HirCall call when MirTypeContracts.SupportsCall(call.Selection, _source.StorageShapes):
				return LowerCall(call);

			default:
				throw Unsupported(operation);
		}
	}

	/// <summary>
	/// A callable operator is an ordinary receiverless associated invocation.
	/// HIR already selected its signature and converted its operands; MIR
	/// neither resolves the spelling again nor applies another conversion.
	/// </summary>
	private MirValueId LowerUserOperator(HirOrigin origin, HirSignature signature, params HirOperationId[] operands)
	{
		var arguments = ImmutableArray.CreateBuilder<MirValueId>(operands.Length);
		var effective = ImmutableArray.CreateBuilder<HirCallArgument>(operands.Length);
		for (var index = 0; index < operands.Length; index++)
		{
			var operand = operands[index];
			var parameter = signature.Parameters[index];
			arguments.Add(LowerValue(operand));
			effective.Add(new HirCallArgument(index, parameter.Type, parameter.PassingMode,
				_source.GetOperation(operand).Origin, null, null));
		}

		var selection = new HirCallSelection(signature, CallableKind.Associated, 0, false, false, false,
			operands.Length, effective.MoveToImmutable())
		{
			QueryRevision = _source.SourceExtent?.Revision
		};
		return _builder.AppendValue(new MirInvoke(origin, signature.ReturnType, selection, arguments.MoveToImmutable()));
	}

	/// <summary>
	/// The selected receiver address is captured before the effective
	/// argument vector. Constructor destinations are reserved, not read.
	/// </summary>
	private MirValueId LowerCall(HirCall call)
	{
		if (call.Selection.Receiver?.Source.Kind == HirReceiverKind.ConstructorDestination)
		{
			if (call.ReceiverPlace is not { } receiver || _source.GetOperation(receiver) is not HirConstructionPlace destination)
				throw Unsupported(call);

			var place = _builder.AppendPlace(new MirConstructionAddress(destination.Origin, destination.Type));
			var arguments = LowerArguments(call);
			return _builder.AppendValue(new MirConstruct(call.Origin, call.Type, place, call.Selection, arguments));
		}

		MirPlaceId? captured = call.ReceiverPlace is { } source ? LowerPlace(source) : null;
		var operands = LowerArguments(call);
		return _builder.AppendValue(new MirInvoke(call.Origin, call.Type, call.Selection, operands) { Receiver = captured });
	}

	private ImmutableArray<MirValueId> LowerArguments(HirCall call)
	{
		var arguments = ImmutableArray.CreateBuilder<MirValueId>(call.Arguments.Length);
		foreach (var argument in call.Arguments)
		{
			arguments.Add(LowerValue(argument));
		}

		return arguments.MoveToImmutable();
	}

	/// <summary>
	/// Every generated callable has its own graph revision. Failure to
	/// lower a reachable generated body prevents publication of its parent.
	/// </summary>
	private MirBody LowerGenerated(HirBody source, HirOperation owner)
	{
		var result = _lowerGenerated is null ? Lower(new HirConcreteBody(source)) : _lowerGenerated(source);
		if (result is MirLoweredBody lowered)
			return lowered.Body;

		throw new UnsupportedOperation(owner.Origin, ((MirUnavailableBody)result).Reason);
	}

	private static UnsupportedOperation Unsupported(HirOperation operation)
	{
		return new UnsupportedOperation(operation.Origin, operation.GetType().Name);
	}
}
