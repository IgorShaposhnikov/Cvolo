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

/// <summary>
/// Identifies one instruction or exit edge that carries an elaborated
/// cleanup operation list.
/// </summary>
internal sealed record MirCleanupEffect(MirBlockId Block, int InstructionOrdinal, int EdgeOrdinal);

/// <summary>
/// Immutable cleanup elaboration receipt tying the inserted effect sites to
/// the exact graph revision and body instance they were produced for.
/// </summary>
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
	private readonly Dictionary<HirLocalId, MirPlaceId> _reservations = CollectReservations(body);

	private readonly Dictionary<HirLocalId, HirRegionId> _owners = CollectOwners(body);

	/// <summary>
	/// Elaborates cleanup operations into the graph, remaps the graph
	/// revision and records the inserted effect sites in a cleanup receipt.
	/// </summary>
	internal MirBody Elaborate()
	{
		if (!ExtensionPlansValid(body) || !AllocationBindingsValid())
		{
			throw new InvalidOperationException("Synthetic extension plans failed admission before cleanup elaboration.");
		}

		var blocks = body.Blocks
			.Select(ElaborateBlock)
			.ToImmutableArray();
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

	/// <summary>
	/// Collects the ordered instruction and exit effect sites that carry
	/// elaborated cleanup operations for one graph revision.
	/// </summary>
	internal static ImmutableArray<MirCleanupEffect> CollectEffects(MirBody graph)
	{
		var result = ImmutableArray.CreateBuilder<MirCleanupEffect>();

		foreach (var block in graph.Blocks.OrderBy(block => block.Id.Ordinal))
		{
			for (var ordinal = 0; ordinal < block.Instructions.Length; ordinal++)
			{
				var instruction = block.Instructions[ordinal];
				if (HasElaboratedOperations(instruction))
				{
					result.Add(new MirCleanupEffect(block.Id, ordinal, -1));
				}
			}

			if (block.Terminator is MirReturn returned)
			{
				if (!returned.CleanupOperations.IsDefaultOrEmpty)
				{
					result.Add(new MirCleanupEffect(block.Id, -1, -1));
				}
			}

			var edgeOrdinal = 0;

			foreach (var edge in MirControlFlow.Successors(block.Terminator))
			{
				if (!edge.CleanupOperations.IsDefaultOrEmpty)
				{
					result.Add(new MirCleanupEffect(block.Id, -1, edgeOrdinal));
				}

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
		if (!ExtensionPlansValid(body))
		{
			return false;
		}

		if (!AllocationBindingsValid())
		{
			return false;
		}

		if (body.CleanupReceipt is not { } receipt)
		{
			return false;
		}

		if (!ReferenceEquals(receipt.ElaboratedRevision, body.Revision))
		{
			return false;
		}

		if (!Equals(receipt.ElaboratedInstance, body.BodyInstanceId))
		{
			return false;
		}

		if (!receipt.Effects.SequenceEqual(CollectEffects(body)))
		{
			return false;
		}

		if (body.CleanupFacts is { } cleanupFacts)
		{
			if (!MirCleanupPlanner.Validate(body, cleanupFacts, out _))
			{
				return false;
			}
		}

		foreach (var block in body.Blocks)
		{
			for (var ordinal = 0; ordinal < block.Instructions.Length; ordinal++)
			{
				var instruction = block.Instructions[ordinal];
				if (instruction is MirDestroyOld destroy)
				{
					if (!Matches(destroy.Operations, InstructionOperations(block, ordinal)))
					{
						return false;
					}
				}

				if (instruction is MirDiscardOwner discard)
				{
					if (!Matches(discard.Operations, InstructionOperations(block, ordinal)))
					{
						return false;
					}
				}
			}

			if (block.Terminator is MirReturn returned)
			{
				if (!Matches(returned.CleanupOperations, ExitOperations(block, null)))
				{
					return false;
				}
			}

			foreach (var edge in MirControlFlow.Successors(block.Terminator))
			{
				if (!Matches(edge.CleanupOperations, ExitOperations(block, edge.Target)))
				{
					return false;
				}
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
				{
					return false;
				}

				var local = body.Locals[cleanup.Local.Ordinal];
				var ownerId = OwnerObligationId.ForLocal(cleanup.Local);

				if (!_reservations.TryGetValue(local.Id, out var reservation))
				{
					return false;
				}

				if (!MirCleanupPlanner.TryResolveSelection(body, local, reservation, out _))
				{
					return false;
				}

				var allocation = MirCleanupPlanner.ResolveAllocation(body, local, reservation, ownerId);
				if (!allocation.IsValid())
				{
					return false;
				}

				if (allocation.Provider == MirAllocationProvider.Hosted && !allocation.RequiresProviderCall)
				{
					return false;
				}
			}
		}

		return true;
	}

	/// <summary>
	/// Checks that allocation, panic and text plans are explicit arrays and
	/// every plan entry satisfies its validator for the graph.
	/// </summary>
	private static bool ExtensionPlansValid(MirBody graph)
	{
		if (graph.AllocationPlans.IsDefault)
		{
			return false;
		}

		if (graph.PanicPlans.IsDefault)
		{
			return false;
		}

		if (graph.TextPlans.IsDefault)
		{
			return false;
		}

		if (!graph.AllocationPlans.All(plan => plan is not null && MirAllocationPlanValidator.IsValid(graph, plan)))
		{
			return false;
		}

		if (!graph.PanicPlans.All(plan => plan is not null && MirPanicPlanValidator.IsValid(graph, plan)))
		{
			return false;
		}

		return graph.TextPlans.All(plan => plan is not null && MirTextPlanValidator.IsValid(graph, plan));
	}

	/// <summary>
	/// Checks that an operation list is explicit and equals the expected
	/// bound cleanup steps in order.
	/// </summary>
	private static bool Matches(ImmutableArray<MirBoundCleanupStep> actual, ImmutableArray<MirBoundCleanupStep> expected)
	{
		if (actual.IsDefault)
		{
			return false;
		}

		return actual.SequenceEqual(expected);
	}

	/// <summary>
	/// Maps each local with a heap reservation instruction to its
	/// reservation place in the body block order.
	/// </summary>
	private static Dictionary<HirLocalId, MirPlaceId> CollectReservations(MirBody body)
	{
		return body.Blocks
			.SelectMany(block => block.Instructions
				.Select((instruction, ordinal) => (block.Id, ordinal, instruction)))
			.Where(entry => entry.instruction is MirHeapReserve)
			.ToDictionary(
				entry => ((MirHeapReserve)entry.instruction).Local,
				entry => new MirPlaceId(entry.Id, entry.ordinal));
	}

	/// <summary>
	/// Maps each owned local to the lexical scope that declared its cleanup
	/// ownership.
	/// </summary>
	private static Dictionary<HirLocalId, HirRegionId> CollectOwners(MirBody body)
	{
		return body.Scopes
			.SelectMany(scope => scope.OwnedCleanup
				.Select(local => (local, scope.Id)))
			.ToDictionary(entry => entry.local, entry => entry.Id);
	}

	/// <summary>
	/// Rebuilds one block with elaborated cleanup operations and edges for
	/// the current cleanup pass.
	/// </summary>
	private MirBlock ElaborateBlock(MirBlock block)
	{
		return block with
		{
			Instructions = block.Instructions
				.Select((instruction, ordinal) => ElaborateInstruction(block, instruction, ordinal))
				.ToImmutableArray(),
			Terminator = ElaborateTerminator(block)
		};
	}

	/// <summary>
	/// Rewrites one instruction when it owns an inserted cleanup operation
	/// list and returns other instructions unchanged.
	/// </summary>
	private MirInstruction ElaborateInstruction(MirBlock block, MirInstruction instruction, int ordinal)
	{
		return instruction switch
		{
			MirDestroyOld destroy => destroy with { Operations = InstructionOperations(block, ordinal) },
			MirDiscardOwner discard => discard with { Operations = InstructionOperations(block, ordinal) },
			_ => instruction
		};
	}

	/// <summary>
	/// Checks whether one instruction carries non-empty elaborated cleanup
	/// operations produced by this pass.
	/// </summary>
	private static bool HasElaboratedOperations(MirInstruction instruction)
	{
		if (instruction is MirDestroyOld destroy)
		{
			return !destroy.Operations.IsDefaultOrEmpty;
		}

		if (instruction is MirDiscardOwner discard)
		{
			return !discard.Operations.IsDefaultOrEmpty;
		}

		return false;
	}

	/// <summary>
	/// Binds cleanup edge programs to every terminator success edge for one
	/// block and preserves trap terminators unchanged.
	/// </summary>
	private MirTerminator ElaborateTerminator(MirBlock block)
	{
		return block.Terminator switch
		{
			MirGoto jump => jump with { Edge = Bind(jump.Edge) },
			MirDeferPending pending => pending with { Pending = Bind(pending.Pending), Empty = Bind(pending.Empty) },
			MirDeferDispatch dispatch => dispatch with
			{
				Arms = dispatch.Arms
					.Select(arm => arm with { Edge = Bind(arm.Edge) })
					.ToImmutableArray(),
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
				Cases = dispatch.Cases
					.Select(arm => arm with { Edge = Bind(arm.Edge) })
					.ToImmutableArray(),
				Otherwise = Bind(dispatch.Otherwise)
			},
			MirEnterCleanup enter => enter with { Entry = Bind(enter.Entry) },
			MirResumeCleanup resume => resume with
			{
				Routes = resume.Routes
					.Select(route => route with { Continuation = Bind(route.Continuation) })
					.ToImmutableArray()
			},
			MirReturn returned => returned with { CleanupOperations = ExitOperations(block, null) },
			MirTrap => block.Terminator,
			_ => throw new InvalidOperationException("Unknown MIR cleanup edge.")
		};

		// <summary>
		// Binds the exit cleanup operations of one edge leaving this block
		// while preserving its target and arguments.
		// </summary>
		MirEdge Bind(MirEdge edge)
		{
			return edge with { CleanupOperations = ExitOperations(block, edge.Target) };
		}
	}

	/// <summary>
	/// Builds the ordered cleanup operations for one exit site from the
	/// graph's symbolic obligations and allocation bindings.
	/// </summary>
	private ImmutableArray<MirBoundCleanupStep> ExitOperations(MirBlock block, MirBlockId? target)
	{
		var obligations = body.ExitCleanup.GetValueOrDefault(new MirExitSite(block.Id, target), []);
		var operations = ImmutableArray.CreateBuilder<MirBoundCleanupStep>();

		foreach (var obligation in obligations)
		{
			var local = body.Locals[obligation.Local.Ordinal];
			var scope = _owners[local.Id];

			if (obligation.DestroysValue)
			{
				AppendRecipe(operations, local.Type, scope, local.Origin, local: local.Id);
			}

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

		if (target is null)
		{
			if (block.Terminator is MirReturn)
			{
				AppendDestructorChildren(operations, block.Terminator.Origin);
			}
		}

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
		if (body.DestructorOwner is not { } owner)
		{
			return;
		}

		if (body.Receiver is not { } receiver)
		{
			return;
		}

		if (!MirCallEffects.PreservesDestructorChildren(body, effects))
		{
			return;
		}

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

	/// <summary>
	/// Elaborates the cleanup operations owned by one replacement or discard
	/// instruction according to its preceding transaction and place type.
	/// </summary>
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

	/// <summary>
	/// Appends the bound drop recipe for one type when a recipe exists and
	/// rebases its internal parent ordinals onto the operation list.
	/// </summary>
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
