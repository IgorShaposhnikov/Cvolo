using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Derives canonical exit/replacement cleanup plans from elaborated ownership,
/// drop recipe and allocation facts. Plans never consult source names or
/// physical layouts, and a parent obligation covers children explicitly.
/// </summary>
internal static class MirCleanupPlanner
{
	internal static MirCleanupFactSnapshot Build(MirBody body, IMirOwnershipFlowFacts? flow = null,
		MirCallEffects? effects = null)
	{
		var owners = ImmutableDictionary.CreateBuilder<OwnerObligationId, OwnerObligation>();
		var allocations = ImmutableDictionary.CreateBuilder<AllocationObligationId, AllocationObligation>();
		var plans = ImmutableDictionary.CreateBuilder<MirExitSite, ExitActionPlan>();
		var moves = MoveEvidence(body);
		var reservations = body.Blocks
			.SelectMany(block => block.Instructions.Select((instruction, ordinal) => (block, ordinal, instruction)))
			.OfType<(MirBlock, int, MirInstruction)>()
			.Where(item => item.Item3 is MirHeapReserve)
			.ToDictionary(item => ((MirHeapReserve)item.Item3).Local, item => new MirPlaceId(item.Item1.Id, item.Item2));
		var sites = CollectSites(body);
		foreach (var site in sites)
		{
			var actions = ImmutableArray.CreateBuilder<CleanupAction>();
			var obligations = body.ExitCleanup.GetValueOrDefault(site, []);
			var transferred = site.Target is null && body.Blocks[site.Source.Ordinal].Terminator is MirReturn returned
				? returned.TransferredBackings.Select(place => place.Block).ToHashSet()
				: [];
			foreach (var cleanup in obligations)
			{
				var local = body.Locals[cleanup.Local.Ordinal];
				var ownerId = OwnerObligationId.ForLocal(cleanup.Local);
				var childOwnerIds = BuildChildren(body, ownerId, local.Type);
				var hasDestroy = cleanup.DestroysValue;
				var disposition = hasDestroy ? OwnerRequiredDisposition.Destroyed
					: moves.Contains(cleanup.Local) ? OwnerRequiredDisposition.Transferred : OwnerRequiredDisposition.NoAction;
				var ownerFact = new OwnerObligation(ownerId, cleanup.Local, ScopeOf(body, cleanup.Local), local.Type,
					disposition, childOwnerIds.ToImmutableArray())
				{
					IsConditional = cleanup.ConditionalValue || cleanup.ConditionalBacking,
					MayBeUnavailable = cleanup.MayBeUnpublished,
					Reservation = reservations.GetValueOrDefault(cleanup.Local)
				};
				if (!owners.TryGetValue(ownerId, out var existingOwner)
					|| !existingOwner.Disposition.Equals(OwnerRequiredDisposition.Destroyed) && hasDestroy)
					owners[ownerId] = ownerFact;

				AppendDeferAndFinally(body, site, local.Origin, actions);
				AppendOwnerDestruction(body, site, local, cleanup, ownerId, childOwnerIds, actions);
				if (cleanup.ReleasesBacking)
				{
					AppendBackingRelease(body, site, local, cleanup, ownerId, reservations.GetValueOrDefault(cleanup.Local),
						allocations, actions);
				}
				else if (!cleanup.DestroysValue && moves.Contains(cleanup.Local))
				{
					actions.Add(NewAction(ownerId, CleanupActionKind.NoAction, CleanupActivationCondition.Always, ScopeOf(body, cleanup.Local),
						local.Origin, actions.Count, local: cleanup.Local) with
					{
						Reason = NoActionReason.Moved,
						RequiredDisposition = OwnerRequiredDisposition.Transferred
					});
				}
				else if (!cleanup.DestroysValue && !cleanup.ReleasesBacking)
				{
					actions.Add(NewAction(ownerId, CleanupActionKind.NoAction, CleanupActivationCondition.Always, ScopeOf(body, cleanup.Local),
						local.Origin, actions.Count, local: cleanup.Local) with
					{
						Reason = NoActionReason.Unavailable,
						RequiredDisposition = OwnerRequiredDisposition.NoAction
					});
				}

				actions.Add(NewAction(ownerId, CleanupActionKind.EndStorage, CleanupActivationCondition.Always, ScopeOf(body, cleanup.Local),
					local.Origin, actions.Count, local: cleanup.Local));
			}

			AppendNoOwnerEvidence(body, site, actions, moves, owners);
			var plan = new ExitActionPlan(site, actions.ToImmutable(), site.Target, body.Revision);
			plans[site] = plan;
		}

		return new MirCleanupFactSnapshot(body.Revision, body.BodyInstanceId, owners.ToImmutable(), allocations.ToImmutable(),
			plans.ToImmutable());
	}

	internal static bool Validate(MirBody body, MirCleanupFactSnapshot snapshot, out string reason)
	{
		reason = string.Empty;
		if (!snapshot.Matches(body) || !ReferenceEquals(snapshot.Revision, body.Revision))
		{
			reason = "Cleanup facts are bound to a different graph revision.";
			return false;
		}

		var recipeTypes = body.DropRecipes.Keys.ToHashSet();
		foreach (var pair in snapshot.Plans)
		{
			var plan = pair.Value;
			if (!ReferenceEquals(plan.ProofRevision, body.Revision) || plan.Edge != pair.Key)
			{
				reason = "Cleanup plan proof revision does not match the exact graph.";
				return false;
			}

			var seen = new HashSet<string>(StringComparer.Ordinal);
			var discharged = new HashSet<OwnerObligationId>();
			var releasedBackings = new HashSet<AllocationObligationId>();
			foreach (var action in plan.OrderedActions)
			{
				if (string.IsNullOrWhiteSpace(action.ActionId) || !seen.Add(action.ActionId))
				{
					reason = "Cleanup plan contains a missing or duplicated action identity.";
					return false;
				}

				if (!snapshot.Owners.TryGetValue(action.Owner, out var owner))
				{
					if (action.Kind is not (CleanupActionKind.ExecuteRegisteredDefer or CleanupActionKind.ExecuteFinally)
						|| !action.Owner.Value.StartsWith("action:", StringComparison.Ordinal))
					{
						reason = "Cleanup plan refers to an owner fact outside this graph.";
						return false;
					}

					if (!seen.Contains(action.ActionId) || action.RequiredDisposition != OwnerRequiredDisposition.NoAction)
					{
						reason = "Cleanup action authority is malformed.";
						return false;
					}

					continue;
				}

				if (action.Kind == CleanupActionKind.DropExactOwner)
				{
					if (owner.Disposition == OwnerRequiredDisposition.Transferred)
					{
						reason = "A transferred owner cannot retain a local drop action.";
						return false;
					}

					if (!discharged.Add(action.Owner))
					{
						reason = "An owner obligation was discharged more than once.";
						return false;
					}

					if (!recipeTypes.Contains(owner.Type) && !action.RecipeSteps.IsEmpty)
					{
						reason = "Drop action cites a recipe outside the frozen shape contract.";
						return false;
					}
				}

				if (action.Kind == CleanupActionKind.FreeExactBacking)
				{
					if (action.Allocation is not { } allocationId
						|| !releasedBackings.Add(allocationId)
						|| !snapshot.Allocations.TryGetValue(allocationId, out var allocation)
						|| !allocation.IsValid()
						|| !allocation.RequiresProviderCall
						|| !string.Equals(action.AllocatorIdentity, allocation.AllocatorIdentity, StringComparison.Ordinal)
						|| !string.Equals(action.AllocatorInstanceIdentity, allocation.AllocatorInstanceIdentity, StringComparison.Ordinal)
						|| !string.Equals(action.PlanIdentity, allocation.PlanIdentity, StringComparison.Ordinal)
						|| action.AllocationProvider != allocation.Provider
						|| action.ByteLength != allocation.ByteLength
						|| action.InitializedExtent != allocation.InitializedExtent
						|| action.RecipeSteps.Length != 3
						|| action.RecipeSteps[0] != MirDropStepKind.GuardBacking
						|| action.RecipeSteps[1] != MirDropStepKind.ReleaseBacking
						|| action.RecipeSteps[2] != MirDropStepKind.DischargeBacking)
					{
						reason = "Backing release does not match the exact allocation identity and allocator.";
						return false;
					}
				}

				if (action.Kind == CleanupActionKind.NoAction && action.Reason == NoActionReason.None)
				{
					reason = "NoAction cleanup requires an explicit disposition reason.";
					return false;
				}

				if (action.Allocation is { } boundAllocation && snapshot.Allocations.TryGetValue(boundAllocation, out var bound)
					&& !string.Equals(action.PlanIdentity, bound.PlanIdentity, StringComparison.Ordinal)
					&& action.Kind != CleanupActionKind.Conditional)
				{
					reason = "Cleanup action allocation plan identity differs from the resolved plan.";
					return false;
				}
			}
		}

		var sites = CollectSites(body).ToArray();
		if (!sites.All(snapshot.Plans.ContainsKey))
		{
			reason = "Cleanup facts do not cover every reachable graph exit.";
			return false;
		}

		var representedOwners = snapshot.Plans.Values.SelectMany(plan => plan.OrderedActions).Select(action => action.Owner)
			.ToHashSet();
		if (snapshot.Owners.Keys.Any(owner => !representedOwners.Contains(owner)))
		{
			reason = "An active owner obligation has no cleanup disposition.";
			return false;
		}

		foreach (var pair in snapshot.Allocations)
		{
			if (!snapshot.Owners.ContainsKey(pair.Value.Owner))
			{
				reason = "Allocation obligation has no owning resource.";
				return false;
			}

			if (pair.Value.Provider is MirAllocationProvider.Borrowed or MirAllocationProvider.Static or MirAllocationProvider.Sentinel
				&& pair.Value.RequiresProviderCall)
			{
				reason = "A borrowed, static or sentinel backing cannot release through a provider.";
				return false;
			}

			if (!pair.Value.IsValid())
			{
				reason = "Allocation obligation is malformed.";
				return false;
			}
		}

		var released = snapshot.Plans.Values.SelectMany(plan => plan.OrderedActions)
			.Where(action => action.Kind == CleanupActionKind.FreeExactBacking && action.Allocation is not null)
			.Select(action => action.Allocation!.Value)
			.ToHashSet(StringComparer.Ordinal);
		if (snapshot.Allocations.Any(pair => pair.Value.RequiresProviderCall && !released.Contains(pair.Key.Value)))
		{
			reason = "A provider-backed allocation obligation has no exact release action.";
			return false;
		}

		return true;
	}

	private static IEnumerable<MirExitSite> CollectSites(MirBody body)
	{
		var seen = new HashSet<MirExitSite>();
		foreach (var block in body.Blocks)
		{
			foreach (var edge in MirControlFlow.Successors(block.Terminator))
			{
				var site = new MirExitSite(block.Id, edge.Target);
				if (seen.Add(site))
					yield return site;
			}

			if (block.Terminator is MirReturn)
			{
				var site = new MirExitSite(block.Id, null);
				if (seen.Add(site))
					yield return site;
			}
		}

		foreach (var site in body.ExitCleanup.Keys)
		{
			if (seen.Add(site))
				yield return site;
		}
	}

	private static void AppendOwnerDestruction(MirBody body, MirExitSite site, HirLocal local, MirLocalCleanup cleanup,
		OwnerObligationId ownerId, HashSet<OwnerObligationId> children, ImmutableArray<CleanupAction>.Builder actions)
	{
		var scope = site.Target is null ? body.RootScope : ScopeAt(body, site.Target.Value);
		if (!cleanup.DestroysValue)
			return;

		var condition = cleanup.ConditionalValue ? CleanupActivationCondition.IfValueLive : CleanupActivationCondition.Always;
		var recipe = body.DropRecipes.TryGetValue(local.Type, out var steps) ? steps : [];
		var hasCustomDestructor = recipe.Any(step => step.Kind == MirDropStepKind.InvokeDestructor);
		var childCoverage = hasCustomDestructor ? children.ToImmutableArray() : children.ToImmutableArray();
		if (cleanup.ConditionalValue)
		{
			actions.Add(NewAction(ownerId, CleanupActionKind.Conditional, CleanupActivationCondition.IfValueLive, scope, local.Origin,
				actions.Count, local: cleanup.Local) with
			{
				RequiredDisposition = OwnerRequiredDisposition.Destroyed,
				ChildCoverage = childCoverage,
				RecipeSteps = recipe.Select(step => step.Kind).ToImmutableArray()
			});
		}

		actions.Add(NewAction(ownerId, CleanupActionKind.DropExactOwner, condition, scope, local.Origin, actions.Count,
			local: cleanup.Local) with
		{
			RequiredDisposition = OwnerRequiredDisposition.Destroyed,
			ChildCoverage = childCoverage,
			RecipeSteps = recipe.Select(step => step.Kind).ToImmutableArray(),
			Dependencies = ["mir.ownership", "mir.recipe:" + local.Type.ToDebugString()]
		});
	}

	/// <summary>
	/// Resolves one allocation obligation from the exact selected allocation
	/// plan bound to the reservation, local, graph revision and original
	/// descriptor. Missing or synthetic-only plans never fall back to a
	/// placeholder provider, allocator name or byte length.
	/// </summary>
	internal static AllocationObligation ResolveAllocation(MirBody body, HirLocal local, MirPlaceId? reservation,
		OwnerObligationId ownerId)
	{
		var id = AllocationObligationId.ForLocal(local.Id, reservation);
		var plan = FindAllocation(body, local, reservation);
		if (plan is null)
		{
			var missingProvider = local.IsHeapAllocated ? MirAllocationProvider.Hosted : MirAllocationProvider.Borrowed;
			return new AllocationObligation(id, ownerId, local.Type, missingProvider, null, 0, 0, 0)
			{
				Reservation = reservation,
				Local = local.Id
			};
		}

		var descriptor = plan.Descriptor;
		var elementCount = descriptor.ElementCount > int.MaxValue ? int.MaxValue : (int)descriptor.ElementCount;
		var elementSize = descriptor.ElementSize > int.MaxValue ? int.MaxValue : (int)descriptor.ElementSize;
		return new AllocationObligation(id, ownerId, local.Type, descriptor.Provider, descriptor.ProviderIdentity,
			descriptor.DynamicElementCount ? descriptor.ElementStride : descriptor.ByteLength, elementCount, elementSize)
		{
			PlanIdentity = MirAllocationContract.PlanIdentity(plan),
			AllocatorInstanceIdentity = plan.AllocatorInstanceIdentity,
			Reservation = reservation,
			Local = local.Id,
			ElementType = descriptor.ElementType,
			ElementStride = descriptor.ElementStride,
			ElementAlignment = descriptor.ElementAlignment,
			LayoutProvenance = descriptor.LayoutProvenance,
			DynamicElementCount = descriptor.DynamicElementCount,
			InitializedExtent = plan.LivePrefix?.InitializedExtent
		};
	}

	/// <summary>
	/// Verifies that every release obligation resolves to an exact valid
	/// plan, and that no real allocation plan is synthetic-only evidence.
	/// </summary>
	internal static bool TryResolveSelection(MirBody body, HirLocal local, MirPlaceId? reservation, out MirAllocationPlan? plan)
	{
		plan = reservation is null || body.AllocationPlans.IsDefault ? null : body.AllocationPlans.FirstOrDefault(candidate =>
			candidate is not null && candidate.Reservation == reservation && candidate.Local == local.Id
				&& candidate.Descriptor is not null && candidate.Descriptor.Type.Equals(local.Type)
				&& MirAllocationPlanValidator.IsValid(body, candidate));
		return plan is not null;
	}

	private static void AppendBackingRelease(MirBody body, MirExitSite site, HirLocal local, MirLocalCleanup cleanup,
		OwnerObligationId ownerId, MirPlaceId? reservation,
		ImmutableDictionary<AllocationObligationId, AllocationObligation>.Builder allocations,
		ImmutableArray<CleanupAction>.Builder actions)
	{
		var scope = site.Target is null ? body.RootScope : ScopeAt(body, site.Target.Value);
		var allocation = ResolveAllocation(body, local, reservation, ownerId);
		var id = allocation.Id;
		if (!allocations.ContainsKey(id))
			allocations.Add(id, allocation);

		if (cleanup.ConditionalBacking)
		{
			actions.Add(NewAction(ownerId, CleanupActionKind.Conditional, CleanupActivationCondition.IfBackingAcquired, scope,
				local.Origin, actions.Count, local: local.Id) with
			{
				Allocation = id,
				AllocatorIdentity = allocation.AllocatorIdentity,
				AllocatorInstanceIdentity = allocation.AllocatorInstanceIdentity,
				PlanIdentity = allocation.PlanIdentity,
				ByteLength = allocation.ByteLength,
				InitializedExtent = allocation.InitializedExtent,
				AllocationProvider = allocation.Provider
			});
		}

		switch (allocation.Provider)
		{
			case MirAllocationProvider.Hosted:
				actions.Add(NewAction(ownerId, CleanupActionKind.FreeExactBacking, cleanup.ConditionalBacking
					? CleanupActivationCondition.IfBackingAcquired : CleanupActivationCondition.Always, scope, local.Origin,
					actions.Count, local: local.Id) with
				{
					Allocation = id,
					AllocatorIdentity = allocation.AllocatorIdentity,
					AllocatorInstanceIdentity = allocation.AllocatorInstanceIdentity,
					PlanIdentity = allocation.PlanIdentity,
					ByteLength = allocation.ByteLength,
					InitializedExtent = allocation.InitializedExtent,
					AllocationProvider = allocation.Provider,
					Dependencies = allocation.PlanIdentity is { Length: > 0 } plan
						? ["mir.allocation:" + id.Value, "mir.plan:" + plan]
						: ["mir.allocation:" + id.Value],
					RecipeSteps = [MirDropStepKind.GuardBacking, MirDropStepKind.ReleaseBacking, MirDropStepKind.DischargeBacking]
				});
				break;

			case MirAllocationProvider.Static:
				actions.Add(NewAction(ownerId, CleanupActionKind.NoAction, CleanupActivationCondition.Always, scope, local.Origin,
					actions.Count, local: local.Id) with
				{
					Allocation = id,
					AllocatorIdentity = allocation.AllocatorIdentity,
					AllocatorInstanceIdentity = allocation.AllocatorInstanceIdentity,
					PlanIdentity = allocation.PlanIdentity,
					ByteLength = allocation.ByteLength,
					AllocationProvider = allocation.Provider,
					Reason = NoActionReason.Static,
					RequiredDisposition = OwnerRequiredDisposition.NoAction
				});
				break;

			case MirAllocationProvider.Borrowed:
				actions.Add(NewAction(ownerId, CleanupActionKind.NoAction, CleanupActivationCondition.Always, scope, local.Origin,
					actions.Count, local: local.Id) with
				{
					Allocation = id,
					AllocatorIdentity = allocation.AllocatorIdentity,
					AllocatorInstanceIdentity = allocation.AllocatorInstanceIdentity,
					PlanIdentity = allocation.PlanIdentity,
					ByteLength = allocation.ByteLength,
					AllocationProvider = allocation.Provider,
					Reason = NoActionReason.Borrowed,
					RequiredDisposition = OwnerRequiredDisposition.NoAction
				});
				break;

			case MirAllocationProvider.Sentinel:
				actions.Add(NewAction(ownerId, CleanupActionKind.NoAction, CleanupActivationCondition.Always, scope, local.Origin,
					actions.Count, local: local.Id) with
				{
					Allocation = id,
					AllocatorIdentity = allocation.AllocatorIdentity,
					AllocatorInstanceIdentity = allocation.AllocatorInstanceIdentity,
					PlanIdentity = allocation.PlanIdentity,
					ByteLength = allocation.ByteLength,
					AllocationProvider = allocation.Provider,
					Reason = NoActionReason.Sentinel,
					RequiredDisposition = OwnerRequiredDisposition.NoAction
				});
				break;
		}
	}

	private static MirAllocationPlan? FindAllocation(MirBody body, HirLocal local, MirPlaceId? reservation)
	{
		if (reservation is null || body.AllocationPlans.IsDefault)
			return null;

		MirAllocationPlan? found = null;
		foreach (var plan in body.AllocationPlans)
		{
			if (plan is null || plan.Reservation != reservation || plan.Local != local.Id
				|| plan.Mode == MirAllocationMode.Synthetic || plan.Descriptor is null
				|| !plan.Descriptor.Type.Equals(local.Type))
				continue;

			if (!MirAllocationPlanValidator.IsValid(body, plan))
				return null;

			if (found is not null)
				return null;

			found = plan;
		}

		return found;
	}

	private static void AppendDeferAndFinally(MirBody body, MirExitSite site, HirOrigin origin,
		ImmutableArray<CleanupAction>.Builder actions)
	{
		var block = body.Blocks[site.Source.Ordinal];
		IEnumerable<HirRegionId> exited = site.Target is null && block.Terminator is MirReturn returned
			? returned.ExitedScopes : [];
		foreach (var scope in exited)
		{
			foreach (var action in body.CleanupActions.Where(candidate => candidate.Scope == scope))
			{
				var kind = action.Registration is null ? CleanupActionKind.ExecuteFinally : CleanupActionKind.ExecuteRegisteredDefer;
				var condition = action.IsCounted || action.IsStacked
					? CleanupActivationCondition.IfRegistrationActive
					: action.Registration is null ? CleanupActivationCondition.IfFinallyActive : CleanupActivationCondition.Always;
				var owner = new OwnerObligationId($"action:{action.Entry.Ordinal}:{action.Entry.Ordinal}");
				actions.Add(new CleanupAction(owner, kind, condition, scope, origin)
				{
					ActionId = $"{kind}:{action.Entry.Ordinal}:{action.Entry.Ordinal}:{actions.Count}",
					Ordinal = actions.Count,
					RegisteredAction = action.Registration,
					RequiredDisposition = OwnerRequiredDisposition.NoAction,
					Dependencies = ["mir.cleanup-activation"]
				});
			}
		}
	}

	private static void AppendNoOwnerEvidence(MirBody body, MirExitSite site, ImmutableArray<CleanupAction>.Builder actions,
		HashSet<HirLocalId> moved, ImmutableDictionary<OwnerObligationId, OwnerObligation>.Builder owners)
	{
		if (body.ExitCleanup.ContainsKey(site))
			return;

		var block = body.Blocks[site.Source.Ordinal];
		var scope = ScopeAt(body, block.Id);
		var transferred = block.Terminator is MirReturn returned ? returned.TransferredBackings : [];
		foreach (var local in body.Locals.Where(candidate => moved.Contains(candidate.Id) || transferred.Any(place => place.Block == block.Id)))
		{
			var ownerId = OwnerObligationId.ForLocal(local.Id);
			if (!owners.ContainsKey(ownerId))
			{
				owners.Add(ownerId, new OwnerObligation(ownerId, local.Id, scope, local.Type, OwnerRequiredDisposition.Transferred, [])
				{
					MayBeUnavailable = true
				});
			}

			actions.Add(NewAction(ownerId, CleanupActionKind.NoAction, CleanupActivationCondition.Always, scope, local.Origin,
				actions.Count, local: local.Id) with
			{
				Reason = NoActionReason.Transferred,
				RequiredDisposition = OwnerRequiredDisposition.Transferred
			});
		}
	}

	private static HashSet<HirLocalId> MoveEvidence(MirBody body)
	{
		var moved = new HashSet<HirLocalId>();
		foreach (var block in body.Blocks)
		{
			for (var ordinal = 0; ordinal < block.Instructions.Length; ordinal++)
			{
				var instruction = block.Instructions[ordinal];
				if (instruction is not MirStageMove move)
					continue;

				var source = body.Blocks[move.Source.Block.Ordinal].Instructions[move.Source.Ordinal];
				if (source is MirLocalAddress address)
					moved.Add(address.Local);
			}
		}

		return moved;
	}

	private static HashSet<OwnerObligationId> BuildChildren(MirBody body, OwnerObligationId parent, TypeIdentity type)
	{
		var children = new HashSet<OwnerObligationId>();
		if (!body.DropRecipes.TryGetValue(type, out var recipe))
			return children;

		foreach (var step in recipe.Where(step => step.Kind is MirDropStepKind.SelectField or MirDropStepKind.SelectActiveVariant
			or MirDropStepKind.ReverseArraySlots or MirDropStepKind.SelectDestructorChild))
		{
			if (stepsParentIsRoot(recipe, step))
				children.Add(OwnerObligationId.ForChild(parent, step.Slot ?? -1, step.Type));
		}

		return children;

		static bool stepsParentIsRoot(ImmutableArray<MirDropStep> recipe, MirDropStep step)
		{
			var parent = step.Parent;
			while (parent >= 0 && parent < recipe.Length)
			{
				var current = recipe[parent];
				if (current.Kind == MirDropStepKind.BeginDestroy)
					return true;

				parent = current.Parent;
			}

			return false;
		}
	}

	private static HirRegionId ScopeOf(MirBody body, HirLocalId local)
	{
		foreach (var scope in body.Scopes)
		{
			if (scope.OwnedCleanup.Contains(local))
				return scope.Id;
		}

		return body.RootScope;
	}

	private static HirRegionId ScopeAt(MirBody body, MirBlockId block)
	{
		return block.Ordinal >= 0 && block.Ordinal < body.Blocks.Length ? body.Blocks[block.Ordinal].Scope : body.RootScope;
	}

	private static CleanupAction NewAction(OwnerObligationId owner, CleanupActionKind kind, CleanupActivationCondition condition,
		HirRegionId scope, HirOrigin origin, int ordinal, HirLocalId? local = null)
	{
		return new CleanupAction(owner, kind, condition, scope, origin)
		{
			Ordinal = ordinal,
			ActionId = $"{kind}:{owner.Value}:{ordinal}",
			Local = local
		};
	}
}
