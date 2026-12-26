using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// An elaborated cleanup operation refers to an actual owner in this graph,
/// not merely a type. Parent indices address earlier guards/projections in
/// the same operation list. Backing release uses the local's acquired state;
/// the reservation identity is evidence, not a second evaluated address.
/// </summary>
internal sealed record MirBoundCleanupStep(MirDropStep Step, HirRegionId Scope, HirOrigin Origin,
	HirLocalId? Local = null, MirPlaceId? Place = null, MirValueId? Value = null, MirPlaceId? Reservation = null,
	HirLocalId? Receiver = null)
{
	internal AllocationObligationId? Allocation { get; init; }
	internal string? AllocatorIdentity { get; init; }
	internal string? AllocatorInstanceIdentity { get; init; }
	internal string? PlanIdentity { get; init; }
	internal long ByteLength { get; init; }
	internal MirAllocationProvider? AllocationProvider { get; init; }
	internal int? InitializedExtent { get; init; }
}

internal sealed record MirCleanupEffect(MirBlockId Block, int InstructionOrdinal, int EdgeOrdinal);

internal sealed record MirCleanupReceipt(MirGraphRevision ElaboratedRevision, MirBodyInstanceId? ElaboratedInstance,
	ImmutableArray<MirCleanupEffect> Effects);

/// <summary>
/// Binds canonical recipes to actual exit edges and consuming instruction
/// sites before the graph is published. Edge programs execute only on the
/// selected successor, after staging its operands and before entering the
/// target. This is logical elaboration, not an effect-verified LLVM plan.
/// </summary>
internal sealed class MirCleanupElaboration(MirBody body, MirCallEffects? effects = null)
{
	private readonly Dictionary<HirLocalId, MirPlaceId> _reservations = body.Blocks
		.SelectMany(block => block.Instructions.Select((instruction, ordinal) => (block.Id, ordinal, instruction)))
		.Where(item => item.instruction is MirHeapReserve)
		.ToDictionary(item => ((MirHeapReserve)item.instruction).Local, item => new MirPlaceId(item.Id, item.ordinal));

	private readonly Dictionary<HirLocalId, HirRegionId> _owners = body.Scopes
		.SelectMany(scope => scope.OwnedCleanup.Select(local => (local, scope.Id)))
		.ToDictionary(item => item.local, item => item.Id);

	internal MirBody Elaborate()
	{
		if (!ExtensionPlansValid(body) || !AllocationBindingsValid())
		{
			throw new InvalidOperationException("Synthetic extension plans failed admission before cleanup elaboration.");
		}

		var blocks = body.Blocks.Select(block => block with
		{
			Instructions = block.Instructions.Select((instruction, ordinal) => instruction switch
			{
				MirDestroyOld destroy => destroy with { Operations = InstructionOperations(block, ordinal) },
				MirDiscardOwner discard => discard with { Operations = InstructionOperations(block, ordinal) },
				_ => instruction
			}).ToImmutableArray(),
			Terminator = ElaborateTerminator(block)
		}).ToImmutableArray();
		var elaborated = body with { Blocks = blocks };
		var remapped = MirGraphRemap.RemapRevision(elaborated);
		if (!ExtensionPlansValid(remapped))
		{
			throw new InvalidOperationException("Synthetic extension plans did not survive cleanup revision remapping.");
		}
		var final = remapped with { GraphState = MirGraphState.CleanupElaborated };
		var inserted = CollectEffects(final);
		return final with { CleanupReceipt = new MirCleanupReceipt(final.Revision, final.BodyInstanceId, inserted) };
	}

	internal static ImmutableArray<MirCleanupEffect> CollectEffects(MirBody graph)
	{
		var result = ImmutableArray.CreateBuilder<MirCleanupEffect>();
		foreach (var block in graph.Blocks.OrderBy(block => block.Id.Ordinal))
		{
			for (var ordinal = 0; ordinal < block.Instructions.Length; ordinal++)
			{
				var instruction = block.Instructions[ordinal];
				var inserted = instruction is MirDestroyOld destroy && !destroy.Operations.IsDefaultOrEmpty
					|| instruction is MirDiscardOwner discard && !discard.Operations.IsDefaultOrEmpty;
				if (inserted)
					result.Add(new MirCleanupEffect(block.Id, ordinal, -1));
			}

			if (block.Terminator is MirReturn returned && !returned.CleanupOperations.IsDefaultOrEmpty)
				result.Add(new MirCleanupEffect(block.Id, -1, -1));

			var edgeOrdinal = 0;
			foreach (var edge in MirControlFlow.Successors(block.Terminator))
			{
				if (!edge.CleanupOperations.IsDefaultOrEmpty)
					result.Add(new MirCleanupEffect(block.Id, -1, edgeOrdinal));

				edgeOrdinal++;
			}
		}

		return result.ToImmutable();
	}

	/// <summary>
	/// Reconstructs the expected bound operations after symbolic verification.
	/// Missing, substituted or reordered operations cannot reuse a valid
	/// symbolic plan as proof of a valid elaborated graph.
	/// </summary>
	internal bool IsValid()
	{
		if (!ExtensionPlansValid(body) || !AllocationBindingsValid() || body.CleanupReceipt is not { } receipt
			|| !ReferenceEquals(receipt.ElaboratedRevision, body.Revision)
			|| !Equals(receipt.ElaboratedInstance, body.BodyInstanceId)
			|| !receipt.Effects.SequenceEqual(CollectEffects(body))
			|| body.CleanupFacts is { } cleanupFacts && !MirCleanupPlanner.Validate(body, cleanupFacts, out _))
			return false;

		foreach (var block in body.Blocks)
		{
			for (var ordinal = 0; ordinal < block.Instructions.Length; ordinal++)
			{
				var instruction = block.Instructions[ordinal];
				if (instruction is MirDestroyOld destroy && !Matches(destroy.Operations, InstructionOperations(block, ordinal))
					|| instruction is MirDiscardOwner discard && !Matches(discard.Operations, InstructionOperations(block, ordinal)))
					return false;
			}

			if (block.Terminator is MirReturn returned && !Matches(returned.CleanupOperations, ExitOperations(block, null)))
				return false;

			foreach (var edge in MirControlFlow.Successors(block.Terminator))
			{
				if (!Matches(edge.CleanupOperations, ExitOperations(block, edge.Target)))
					return false;
			}
		}

		return true;
	}

	/// <summary>
	/// Every physical release in the exit contract must resolve to exactly
	/// one non-synthetic allocation plan and exact provider/instance
	/// identity. Missing or mismatched plans never synthesize a release.
	/// </summary>
	private bool AllocationBindingsValid()
	{
		// Explicit empty allocation-plan arrays belong to legacy symbolic
		// graph fixtures that carry no heap plan authority; they cannot
		// reach final proof issuance, which requires real plan bindings.
		if (body.AllocationPlans.IsEmpty)
			return true;

		foreach (var pair in body.ExitCleanup)
		{
			foreach (var cleanup in pair.Value)
			{
				if (!cleanup.ReleasesBacking)
					continue;

				if (cleanup.Local.Ordinal < 0 || cleanup.Local.Ordinal >= body.Locals.Length)
					return false;

				var local = body.Locals[cleanup.Local.Ordinal];
				var ownerId = OwnerObligationId.ForLocal(cleanup.Local);
				if (!_reservations.TryGetValue(local.Id, out var reservation)
					|| !MirCleanupPlanner.TryResolveSelection(body, local, reservation, out _))
					return false;

				var allocation = MirCleanupPlanner.ResolveAllocation(body, local, reservation, ownerId);
				if (!allocation.IsValid() || allocation.Provider == MirAllocationProvider.Hosted && !allocation.RequiresProviderCall)
					return false;
			}
		}

		return true;
	}

	private static bool ExtensionPlansValid(MirBody graph)
	{
		return !graph.AllocationPlans.IsDefault && !graph.PanicPlans.IsDefault && !graph.TextPlans.IsDefault
			&& graph.AllocationPlans.All(plan => plan is not null && MirAllocationPlanValidator.IsValid(graph, plan))
			&& graph.PanicPlans.All(plan => plan is not null && MirPanicPlanValidator.IsValid(graph, plan))
			&& graph.TextPlans.All(plan => plan is not null && MirTextPlanValidator.IsValid(graph, plan));
	}

	private static bool Matches(ImmutableArray<MirBoundCleanupStep> actual, ImmutableArray<MirBoundCleanupStep> expected)
	{
		return !actual.IsDefault && actual.SequenceEqual(expected);
	}

	private MirTerminator ElaborateTerminator(MirBlock block)
	{
		return block.Terminator switch
		{
			MirGoto jump => jump with { Edge = Bind(jump.Edge) },
			MirDeferPending pending => pending with { Pending = Bind(pending.Pending), Empty = Bind(pending.Empty) },
			MirDeferDispatch dispatch => dispatch with
			{
				Arms = dispatch.Arms.Select(arm => arm with { Edge = Bind(arm.Edge) }).ToImmutableArray(),
				Empty = Bind(dispatch.Empty)
			},
			MirBranch branch => branch with { WhenTrue = Bind(branch.WhenTrue), WhenFalse = Bind(branch.WhenFalse) },
			MirResultBranch result => result with { Ok = Bind(result.Ok), Err = Bind(result.Err) },
			MirBoundsBranch bounds => bounds with { Valid = Bind(bounds.Valid), Invalid = Bind(bounds.Invalid) },
			MirLiveBranch live => live with { Live = Bind(live.Live), Unavailable = Bind(live.Unavailable) },
			MirIndexConflictBranch conflict => conflict with { Disjoint = Bind(conflict.Disjoint), Conflict = Bind(conflict.Conflict) },
			MirIntegerBranch integer => integer with { Valid = Bind(integer.Valid), Invalid = Bind(integer.Invalid) },
			MirFloatCastBranch cast => cast with { Valid = Bind(cast.Valid), Invalid = Bind(cast.Invalid) },
			MirOptionBranch optional => optional with { Some = Bind(optional.Some), None = Bind(optional.None) },
			MirArrayIterationBranch iteration => iteration with { InRange = Bind(iteration.InRange), Exhausted = Bind(iteration.Exhausted) },
			MirSliceBoundsBranch bounds => bounds with { Valid = Bind(bounds.Valid), Invalid = Bind(bounds.Invalid) },
			MirSliceIterationBranch iteration => iteration with { InRange = Bind(iteration.InRange), Exhausted = Bind(iteration.Exhausted) },
			MirSwitch dispatch => dispatch with
			{
				Cases = dispatch.Cases.Select(arm => arm with { Edge = Bind(arm.Edge) }).ToImmutableArray(),
				Otherwise = Bind(dispatch.Otherwise)
			},
			MirEnterCleanup enter => enter with { Entry = Bind(enter.Entry) },
			MirResumeCleanup resume => resume with
			{
				Routes = resume.Routes.Select(route => route with { Continuation = Bind(route.Continuation) }).ToImmutableArray()
			},
			MirReturn returned => returned with { CleanupOperations = ExitOperations(block, null) },
			MirTrap => block.Terminator,
			_ => throw new InvalidOperationException("Unknown MIR cleanup edge.")
		};

		MirEdge Bind(MirEdge edge)
		{
			return edge with { CleanupOperations = ExitOperations(block, edge.Target) };
		}
	}

	private ImmutableArray<MirBoundCleanupStep> ExitOperations(MirBlock block, MirBlockId? target)
	{
		var obligations = body.ExitCleanup.GetValueOrDefault(new MirExitSite(block.Id, target), []);
		var operations = ImmutableArray.CreateBuilder<MirBoundCleanupStep>();
		foreach (var obligation in obligations)
		{
			var local = body.Locals[obligation.Local.Ordinal];
			var scope = _owners[local.Id];
			if (obligation.DestroysValue)
				AppendRecipe(operations, local.Type, scope, local.Origin, local: local.Id);

			if (obligation.ReleasesBacking)
			{
				_reservations.TryGetValue(local.Id, out var reservation);
				var allocation = MirCleanupPlanner.ResolveAllocation(body, local, reservation,
					OwnerObligationId.ForLocal(obligation.Local));
				var guard = operations.Count;
				var guardStep = new MirBoundCleanupStep(new MirDropStep(MirDropStepKind.GuardBacking, local.Type, -1), scope, local.Origin,
					Local: local.Id, Reservation: reservation)
				{
					Allocation = allocation.Id,
					AllocatorIdentity = allocation.AllocatorIdentity,
					AllocatorInstanceIdentity = allocation.AllocatorInstanceIdentity,
					PlanIdentity = allocation.PlanIdentity,
					ByteLength = allocation.ByteLength,
					AllocationProvider = allocation.Provider,
					InitializedExtent = allocation.InitializedExtent
				};
				operations.Add(guardStep);
				operations.Add(guardStep with
				{
					Step = new MirDropStep(MirDropStepKind.ReleaseBacking, local.Type, guard)
				});
				operations.Add(guardStep with
				{
					Step = new MirDropStep(MirDropStepKind.DischargeBacking, local.Type, guard)
				});
			}
		}

		if (target is null && block.Terminator is MirReturn)
			AppendDestructorChildren(operations, block.Terminator.Origin);

		return operations.ToImmutable();
	}

	/// <summary>
	/// The receiver is already in Destroying state with whole-live entry
	/// authority. Only the checked user body can establish that the children
	/// remain live. Normal returns discharge them after local cleanup,
	/// never reentering the parent destructor or destroying the reference slot.
	/// </summary>
	private void AppendDestructorChildren(ImmutableArray<MirBoundCleanupStep>.Builder operations, HirOrigin origin)
	{
		if (body.DestructorOwner is not { } owner || body.Receiver is not { } receiver
			|| !MirCallEffects.PreservesDestructorChildren(body, effects))
			return;

		var structure = (HirStructShape)body.StorageShapes[owner];
		for (var index = 0; index < structure.Fields.Length; index++)
		{
			var field = structure.Fields[index];
			if (!MirTypeContracts.IsOwned(field.Type, body.StorageShapes))
				continue;

			var projection = operations.Count;
			var select = new MirDropStep(MirDropStepKind.SelectDestructorChild, field.Type, -1, index, body.Signature.Callable);
			operations.Add(new MirBoundCleanupStep(select, body.RootScope, origin, Receiver: receiver));
			AppendRecipe(operations, field.Type, body.RootScope, origin, receiver: receiver, parent: projection);
		}
	}

	private ImmutableArray<MirBoundCleanupStep> InstructionOperations(MirBlock block, int ordinal)
	{
		var operations = ImmutableArray.CreateBuilder<MirBoundCleanupStep>();
		switch (block.Instructions[ordinal])
		{
			case MirDestroyOld destroy:
				var cleanup = block.Instructions[ordinal - 1] switch
				{
					MirBeginReplacement begin => begin.Cleanup,
					MirBeginConstructorReplacement begin => begin.Cleanup,
					_ => throw new InvalidOperationException("Unverified replacement transaction.")
				};
				if (cleanup != DestinationCleanupPlan.None)
				{
					var place = (MirPlaceInstruction)body.Blocks[destroy.Destination.Block.Ordinal].Instructions[destroy.Destination.Ordinal];
					AppendRecipe(operations, place.Type, block.Scope, destroy.Origin, place: destroy.Destination);
				}
				break;

			case MirDiscardOwner discard:
				var value = (MirValueInstruction)body.Blocks[discard.Value.Block.Ordinal].Instructions[discard.Value.Ordinal];
				AppendRecipe(operations, value.Type, block.Scope, discard.Origin, value: discard.Value);
				break;
		}

		return operations.ToImmutable();
	}

	private void AppendRecipe(ImmutableArray<MirBoundCleanupStep>.Builder operations, TypeIdentity type, HirRegionId scope,
		HirOrigin origin, HirLocalId? local = null, MirPlaceId? place = null, MirValueId? value = null,
		HirLocalId? receiver = null, int parent = -1)
	{
		if (!body.DropRecipes.TryGetValue(type, out var recipe))
			return;

		var offset = operations.Count;
		foreach (var step in recipe)
		{
			var bound = step with { Parent = step.Parent < 0 ? parent : offset + step.Parent };
			operations.Add(new MirBoundCleanupStep(bound, scope, origin, local, place, value, Receiver: receiver));
		}
	}
}
