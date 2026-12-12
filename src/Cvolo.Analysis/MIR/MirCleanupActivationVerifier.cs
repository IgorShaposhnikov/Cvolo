using System.Collections.Immutable;
using Cvolo.Analysis.Dataflow;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Checks activation and discharge for lexical defer and finally, including
/// repeated loop activations. Shared cleanup bodies are
/// traversed with the actual invocation context; a resume never branches
/// to another invocation's continuation. Targeted actions are ordered within
/// their owning activation, not within the registering child scope.
/// </summary>
internal static class MirCleanupActivationVerifier
{
	private sealed record State(ImmutableArray<HirRegionId> Actions, ImmutableHashSet<MirValueId> Owners,
		ImmutableHashSet<HirLocalId> Storage, ImmutableHashSet<HirRegionId> Pending, MirArrayStateFlow.Snapshot Arrays,
		ImmutableDictionary<HirLocalId, Backing> Backings);

	/// <summary>
	/// An acquired allocation belongs to this activation of its local.
	/// Formation and publication do not create another responsibility.
	/// </summary>
	private sealed record Backing(MirPlaceId Reservation, ImmutableHashSet<int> Fields, bool Published = false);

	/// <summary>
	/// Checks activation independently of any published edge plan.
	/// </summary>
	internal static bool IsValid(MirBody body, IReadOnlyDictionary<HirRegionId, MirScope> scopes)
	{
		return TryAnalyze(body, scopes, out _);
	}

	internal static bool TryAnalyze(MirBody body, IReadOnlyDictionary<HirRegionId, MirScope> scopes,
		out ImmutableDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>> exitCleanup, bool elaborated = false, MirControlFlow? flow = null,
		MirCallEffects? effects = null, Dictionary<MirBlockId, ImmutableArray<MirPlaceId>>? inferredTransfers = null)
	{
		exitCleanup = ImmutableDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>>.Empty;
		flow ??= MirControlFlow.Create(body);
		if (flow is null)
			return false;
		var exits = new Dictionary<MirExitSite, ImmutableArray<MirLocalCleanup>>();
		var trackedStorage = scopes.Values.SelectMany(scope => scope.OwnedCleanup).ToImmutableHashSet();
		var parameters = body.Locals.Where(local => local.IsParameter && trackedStorage.Contains(local.Id))
			.Select(local => local.Id).ToImmutableHashSet();
		var counted = body.CleanupActions.Where(action => action.IsCounted).Select(action => action.Scope).ToImmutableHashSet();
		var stacked = body.CleanupActions.Where(action => action.IsStacked).Select(action => action.Scope).ToImmutableHashSet();
		var dynamicActions = counted.Union(stacked);
		var worklist = new FlowWorklist<MirFlowPosition, State>(Join);
		var transitions = new Dictionary<MirFlowPosition, List<MirFlowTransition>>();
		var visited = new HashSet<MirBlockId>();
		var arrayFlow = new MirArrayStateFlow(body, scopes, elaborated, effects);
		if (!Enqueue(new MirFlowPosition(body.Entry, null), [], ImmutableHashSet<MirValueId>.Empty, parameters, ImmutableHashSet<HirRegionId>.Empty, arrayFlow.Entry(),
			ImmutableDictionary<HirLocalId, Backing>.Empty))
			return false;

		while (worklist.TryDequeue(out var position))
		{
			visited.Add(position.Block);
			transitions.TryAdd(position, new List<MirFlowTransition>());
			var block = body.Blocks[position.Block.Ordinal];
			var state = worklist.States[position];
			var active = state.Actions;
			var owners = state.Owners;
			var storage = state.Storage;
			var registrations = state.Pending;
			var arrays = state.Arrays;
			MirArrayStateFlow.Snapshot? beforeLast = null;
			var backings = state.Backings;
			MirReplacementTransaction? replacement = null;
			for (var ordinal = 0; ordinal < block.Instructions.Length; ordinal++)
			{
				var instruction = block.Instructions[ordinal];
				if (!MirReplacementTransaction.Advance(block, ordinal, ref replacement))
					return false;

				if (instruction is MirDeferCaptureAddress capture && position.ActiveInvocation?.Action != capture.Action
					|| instruction is MirTakeDeferOwner take && position.ActiveInvocation?.Action != take.Action)
					return false;

				if (instruction is MirStorageBegin beginStorage && trackedStorage.Contains(beginStorage.Local))
				{
					if (storage.Contains(beginStorage.Local))
						return false;

					storage = storage.Add(beginStorage.Local);
				}

				if (!ApplyBacking(block, ordinal, storage, ref backings))
					return false;

				var consumed = MirOperandUses.Consumed(instruction).ToArray();
				if (ordinal == block.Instructions.Length - 1)
					beforeLast = arrays;

				arrayFlow.Apply(block, ordinal, consumed, ref arrays, false);
				foreach (var operand in consumed)
				{
					if (!Consume(operand, ref owners))
						return false;
				}

				if (instruction is MirBeginReplacement begin && !AvailableOwner(begin.Staged, owners))
					return false;

				if (instruction is MirValueInstruction value && IsOwned(value.Type))
				{
					var identity = new MirValueId(block.Id, ordinal);
					if (owners.Contains(identity))
						return false;

					owners = owners.Add(identity);
				}

				var registered = instruction switch
				{
					MirDeferRegister registration => (HirRegionId?)registration.Action,
					MirFinallyActivate activation => activation.Action,
					_ => null
				};

				if (registered is not { } action)
					continue;

				if (dynamicActions.Contains(action))
				{
					registrations = registrations.Add(action);
					continue;
				}

				if (active.Contains(action))
					return false;

				active = active.Add(action);
			}

			// No ordinary edge, cleanup invocation or return may carry
			// unfinished replacement authority into another block.
			if (replacement is not null)
				return false;

			switch (block.Terminator)
			{
				case MirDeferPending pendingCheck:
					if (!counted.Contains(pendingCheck.Action))
						return false;

					// The finite may-pending fact joins across loop backedges.
					// The runtime test (not this abstraction) selects zero
					// versus one actual registration to consume.
					if (registrations.Contains(pendingCheck.Action)
						&& !Follow(position, pendingCheck.Pending, position.ActiveInvocation, active, owners, storage, registrations, arrays, backings))
						return false;

					if (!Follow(position, pendingCheck.Empty, position.ActiveInvocation, active, owners, storage,
						registrations.Remove(pendingCheck.Action), arrays, backings))
						return false;
					break;

				case MirDeferDispatch dispatch:
					// Pending is a finite may-set, not the runtime stack.
					// The dispatch itself selects only the actual top. The
					// verifier explores all possibly pending actions, and only
					// the empty edge discharges the entire owner's may-set.
					if (dispatch.Owner != block.Scope || dispatch.Arms.Any(arm => !stacked.Contains(arm.Action)))
						return false;

					foreach (var arm in dispatch.Arms)
					{
						if (registrations.Contains(arm.Action)
							&& !Follow(position, arm.Edge, position.ActiveInvocation, active, owners, storage, registrations, arrays, backings))
							return false;
					}

					if (!Follow(position, dispatch.Empty, position.ActiveInvocation, active, owners, storage,
							registrations.Except(dispatch.Arms.Select(arm => arm.Action)), arrayFlow.ClearDispatchedCaptures(dispatch, arrays), backings))
						return false;
					break;

				case MirEnterCleanup enter:
				{
					for (var invocation = position.ActiveInvocation; invocation is not null; invocation = invocation.Parent)
					{
						if (invocation.Action == enter.Action)
							return false;
					}

					if (dynamicActions.Contains(enter.Action))
					{
						if (!registrations.Contains(enter.Action))
							return false;
					}
					else
					{
						var owner = scopes[enter.Action].Parent;
						var last = active.Length - 1;
						while (last >= 0 && scopes[active[last]].Parent != owner)
						{
							last--;
						}

						if (last < 0 || active[last] != enter.Action)
							return false;

						active = active.RemoveAt(last);
					}

					if (enter.Staged is { } staged)
					{
						if (!Consume(staged, ref owners))
							return false;

						arrays = arrayFlow.Suspend(block.Id, staged, arrays);
					}

					var next = new MirCleanupInvocation(block.Id, enter.Action, position.ActiveInvocation);
					if (!Follow(position, enter.Entry, next, active, owners, storage, registrations, arrays, backings))
						return false;

					break;
				}

				case MirResumeCleanup resume:
				{
					if (position.ActiveInvocation is not { } invocation || invocation.Action != resume.Action)
						return false;

					var route = resume.Routes.SingleOrDefault(candidate => candidate.Invocation == invocation.Block);
					if (route is null || !Follow(position, route.Continuation, invocation.Parent, active, owners, storage, registrations, arrays, backings))
						return false;

					break;
				}

				case MirReturn returned:
					if (returned.Value is { } value && !Consume(value, ref owners))
						return false;

					// Terminal blocks have no successor state to propagate.
					// Resolve their backing disposition only after convergence,
					// from the actual evaluated result and active reservations.
					if (!active.IsEmpty || !registrations.IsEmpty || position.ActiveInvocation is not null || !owners.IsEmpty
						|| !arrays.Suspended.IsEmpty)
						return false;

					break;

				case MirTrap:
					// Fatal termination has no normal unwinding obligation.
					break;

				default:
					if (block.Terminator is MirResultBranch branch && !AvailableOwner(branch.Result, owners)
						|| block.Terminator is MirOptionBranch option && !AvailableOwner(option.Option, owners))
						return false;

					foreach (var edge in MirControlFlow.Successors(block.Terminator))
					{
						if (!Follow(position, edge, position.ActiveInvocation, active, owners, storage, registrations, arrayFlow.Refine(block.Terminator, edge, arrays, beforeLast), backings))
							return false;
					}

					break;
			}
		}

		// Availability and known stack expiration are checked on the fixed
		// point, not an incomplete predecessor state encountered at a join.
		var localStorage = body.Locals.Select(local => local.Id).ToImmutableHashSet();
		var valueLiveness = MirValueLiveness.Analyze(body, transitions);
		var slotLiveness = MirReferenceSlotLiveness.Analyze(body, transitions);
		var capturedRoots = MirCapturedLoanVerifier.CapturedRoots(body);
		var exactBackingTransfer = body.Blocks.Any(block => block.Terminator is MirReturn { HasExactBackingSelection: true } or MirReturn { TransferredBackings.IsEmpty: false });
		var heapRoots = exactBackingTransfer
			? body.Locals.Where(local => local.IsHeapAllocated).Select(local => local.Id).ToImmutableHashSet()
			: ImmutableHashSet<HirLocalId>.Empty;
		foreach (var (position, state) in worklist.States)
		{
			var block = body.Blocks[position.Block.Ordinal];
			var arrays = state.Arrays;
			var storage = state.Storage;
			var backings = state.Backings;
			var checksLifetime = !body.AllowsUnsafe && !MirScopeTransitions.ExitPath(scopes, block.Scope).Any(scope => scopes[scope].IsUnsafe);
			for (var ordinal = 0; ordinal < block.Instructions.Length; ordinal++)
			{
				var instruction = block.Instructions[ordinal];
				if (checksLifetime && (arrays.Origins.HasExpiredUse(body, MirOperandUses.Values(body, instruction))
					|| !MirCapturedLoanVerifier.VerifyCallRetention(body, instruction, arrays.Origins, capturedRoots, effects)))
					return false;

				if (checksLifetime && instruction is MirBorrow { CapturesIndex: true } borrow
					&& !MirCapturedLoanVerifier.IsValid(body, flow, position, ordinal, borrow, arrays.Origins,
						valueLiveness.Before(position, ordinal + 1), slotLiveness.Before(position, ordinal + 1)))
					return false;

				if (exactBackingTransfer && (!VerifyBackingTransferCall(body, instruction, arrays.Origins, heapRoots, effects)
					|| !VerifyBackingRetention(body, instruction, arrays.Origins)))
					return false;

				if (block.Terminator is MirReturn)
				{
					// Replay the activation component at this terminal
					// position as well as the value/origin component.
					if (instruction is MirStorageBegin begin && trackedStorage.Contains(begin.Local))
						storage = storage.Add(begin.Local);

					if (!ApplyBacking(block, ordinal, storage, ref backings))
						return false;
				}

				var consumed = MirOperandUses.Consumed(instruction).ToArray();
				if (!arrayFlow.Apply(block, ordinal, consumed, ref arrays, true))
					return false;
			}

			if (block.Terminator is MirReturn returned)
			{
				var requiresExact = exactBackingTransfer
					|| body.StorageShapes.GetValueOrDefault(body.Signature.ReturnType) is HirOptionShape { IsNpo: true };
				if (!RecordReturnExit(block, returned, arrays.Origins, requiresExact, checksLifetime, ref storage, ref backings))
					return false;
			}

			if (checksLifetime && arrays.Origins.HasExpiredUse(body, MirOperandUses.Values(body, block.Terminator)))
				return false;
		}

		// Backward uses are solved over the same reachable positions, with
		// the invocation-specific edges discovered by the forward analysis.
		// A consumed temporary must have no ordinary future use.
		if (!MirValueLiveness.VerifyTransfers(body, transitions, IsOwnedOperand, valueLiveness))
			return false;

		if (dynamicActions.IsEmpty && body.Blocks.Any(block => flow.IsReachable(block.Id) && !visited.Contains(block.Id)))
			return false;

		exitCleanup = exits.Where(pair => !pair.Value.IsEmpty).ToImmutableDictionary();
		return true;

		// The selected source transfer is a claim to verify, not the
		// authority for excluding an owner from cleanup. Resolve complete
		// may/must origins to the currently published reservation at this
		// fixed-point position, then compare the claim and discharge the
		// complement in the ordinary lexical order.
		bool RecordReturnExit(MirBlock block, MirReturn returned, MirReferenceOrigins origins, bool requiresExact,
			bool checksLifetime, ref ImmutableHashSet<HirLocalId> storage, ref ImmutableDictionary<HirLocalId, Backing> backings)
		{
			if (returned.Value is { } value && requiresExact)
			{
				var roots = ImmutableHashSet<HirLocalId>.Empty;
				if (MirReferenceOrigins.CarriesOrigin(body, body.Signature.ReturnType))
				{
					if (origins.Values.TryGetValue(value, out var origin) && origin.IsComplete
						&& !origin.MayBeExpired && origin.RequiredRoots.SetEquals(origin.Roots))
					{
						roots = origin.Roots;
					}
					else if (origin is { MayBeExpired: true } or { Roots.IsEmpty: false } || !IsDirectExternalReference(value, origins))
					{
						return false;
					}
				}

				var selected = new HashSet<MirPlaceId>();
				foreach (var root in roots)
				{
					if (!storage.Contains(root) || !backings.TryGetValue(root, out var backing)
						|| !backing.Published || !TryGetBacking(backing.Reservation, backings, out var owner, out _)
						|| owner.Local != root || owner.Kind != HirHeapKind.Object || IsOwned(owner.Type))
						return false;

					selected.Add(backing.Reservation);
				}

				if (inferredTransfers is not null)
				{
					var activeBackings = backings;
					var ordered = roots.OrderBy(root => root.Ordinal).Select(root => activeBackings[root].Reservation).ToImmutableArray();
					if (inferredTransfers.TryGetValue(block.Id, out var previous))
					{
						if (!previous.SequenceEqual(ordered))
							return false;
					}
					else
					{
						inferredTransfers.Add(block.Id, ordered);
					}
				}
				else if (selected.Count != returned.TransferredBackings.Length || !selected.SetEquals(returned.TransferredBackings))
				{
					return false;
				}

				backings = backings.RemoveRange(roots);
			}
			else
			{
				if (!returned.TransferredBackings.IsEmpty
					|| returned.Value is { } ordinary && checksLifetime && !origins.CanReturn(ordinary, localStorage))
					return false;
			}

			return RecordExit(new MirExitSite(block.Id, null), returned.ExitedScopes, ref storage, ref backings)
				&& storage.IsEmpty && backings.IsEmpty;
		}

		/// <summary>
		/// A direct read of an unexposed immutable reference parameter, or
		/// a direct borrow of internal global storage, retains no allocation
		/// acquired by this callable. This is a return-only proof: external
		/// origins remain unknown for alias and indirect call analysis.
		/// </summary>
		bool IsDirectExternalReference(MirValueId value, MirReferenceOrigins origins)
		{
			if (body.StorageShapes.GetValueOrDefault(body.Signature.ReturnType) is not HirReferenceShape)
				return false;

			switch (body.Blocks[value.Block.Ordinal].Instructions[value.Ordinal])
			{
				case MirRead read when body.Blocks[read.Place.Block.Ordinal].Instructions[read.Place.Ordinal] is MirLocalAddress { IsWritable: false } address:
					return body.Locals[address.Local.Ordinal] is { IsParameter: true, IsMutable: false, IsHeapAllocated: false }
						&& !origins.ExposedStorage.Contains(address.Local);

				case MirBorrow borrow when body.Blocks[borrow.Place.Block.Ordinal].Instructions[borrow.Place.Ordinal] is MirGlobalAddress global:
					return body.GlobalStorage.GetValueOrDefault(global.Global) is { IsForeign: false };

				default:
					return false;
			}
		}

		bool IsOwned(TypeIdentity type)
		{
			return MirTypeContracts.IsOwned(type, body.StorageShapes);
		}

		bool IsOwnedOperand(MirValueId id)
		{
			return body.Blocks[id.Block.Ordinal].Instructions[id.Ordinal] is MirValueInstruction value && IsOwned(value.Type);
		}

		bool AvailableOwner(MirValueId id, ImmutableHashSet<MirValueId> owners)
		{
			return !IsOwnedOperand(id) || owners.Contains(id);
		}

		bool Consume(MirValueId id, ref ImmutableHashSet<MirValueId> owners)
		{
			if (!IsOwnedOperand(id))
				return true;

			if (!owners.Contains(id))
				return false;

			owners = owners.Remove(id);
			return true;
		}

		/// <summary>
		/// Checks acquisition and formation of the current activation.
		/// Incomplete scalar formation owns backing but not a readable value.
		/// </summary>
		bool ApplyBacking(MirBlock block, int ordinal, ImmutableHashSet<HirLocalId> storage,
			ref ImmutableDictionary<HirLocalId, Backing> backings)
		{
			switch (block.Instructions[ordinal])
			{
				case MirHeapReserve reserve:
				{
					if (!storage.Contains(reserve.Local) || backings.ContainsKey(reserve.Local))
						return false;

					backings = backings.Add(reserve.Local, new Backing(new MirPlaceId(block.Id, ordinal), ImmutableHashSet<int>.Empty));
					break;
				}

				case MirHeapInitializeField field:
				{
					if (!TryGetBacking(field.Allocation, backings, out var owner, out var backing)
						|| backing.Published || backing.Fields.Contains(field.FieldOrdinal))
						return false;

					backings = backings.SetItem(owner.Local, backing with { Fields = backing.Fields.Add(field.FieldOrdinal) });
					break;
				}

				case MirHeapPublish publish:
				{
					if (!TryGetBacking(publish.Allocation, backings, out var owner, out var backing) || backing.Published)
						return false;

					if (owner.Kind == HirHeapKind.Object && body.StorageShapes.GetValueOrDefault(owner.Type) is HirStructShape structure
						&& backing.Fields.Count != structure.Fields.Length)
						return false;

					backings = backings.SetItem(owner.Local, backing with { Published = true });
					break;
				}

				case MirLocalAddress address when body.Locals[address.Local.Ordinal].IsHeapAllocated:
					if (!backings.TryGetValue(address.Local, out var current) || !current.Published)
						return false;

					break;
			}

			return true;
		}

		bool TryGetBacking(MirPlaceId reservation, ImmutableDictionary<HirLocalId, Backing> backings,
			out MirHeapReserve owner, out Backing backing)
		{
			if (ReferenceEquals(reservation.Block.Revision, body.Revision)
				&& reservation.Block.Ordinal >= 0 && reservation.Block.Ordinal < body.Blocks.Length
				&& reservation.Ordinal >= 0 && reservation.Ordinal < body.Blocks[reservation.Block.Ordinal].Instructions.Length
				&& body.Blocks[reservation.Block.Ordinal].Instructions[reservation.Ordinal] is MirHeapReserve reserve
				&& backings.TryGetValue(reserve.Local, out var active) && active.Reservation == reservation)
			{
				owner = reserve;
				backing = active;
				return true;
			}

			owner = null!;
			backing = null!;
			return false;
		}

		// Exit lists are compared even when empty: the same physical exit
		// must not silently collapse different activation obligations.
		bool RecordExit(MirExitSite site, ImmutableArray<HirRegionId> exited, ref ImmutableHashSet<HirLocalId> storage,
			ref ImmutableDictionary<HirLocalId, Backing> backings)
		{
			var obligations = ImmutableArray.CreateBuilder<MirLocalCleanup>();
			foreach (var scope in exited)
			{
				foreach (var local in scopes[scope].OwnedCleanup)
				{
					if (!storage.Contains(local))
						continue;

					storage = storage.Remove(local);
					var heap = body.Locals[local.Ordinal].IsHeapAllocated;
					if (heap && !backings.ContainsKey(local))
						continue;

					obligations.Add(new MirLocalCleanup(local, heap)
					{
						DestroysValue = !heap || backings[local].Published
					});
					backings = backings.Remove(local);
				}
			}

			var ordered = obligations.ToImmutable();
			if (exits.TryGetValue(site, out var previous))
				return previous.SequenceEqual(ordered);

			exits.Add(site, ordered);
			return true;
		}

		bool Follow(MirFlowPosition source, MirEdge edge, MirCleanupInvocation? invocation, ImmutableArray<HirRegionId> active,
			ImmutableHashSet<MirValueId> owners, ImmutableHashSet<HirLocalId> storage, ImmutableHashSet<HirRegionId> registrations,
			MirArrayStateFlow.Snapshot arrays, ImmutableDictionary<HirLocalId, Backing> backings)
		{
			// A lexical activation cannot survive an exit from its owner.
			if (active.Concat(registrations).Any(action => scopes[action].Parent is { } owner && edge.ExitedScopes.Contains(owner)))
				return false;

			foreach (var operand in edge.Arguments)
			{
				if (!Consume(operand, ref owners))
					return false;
			}

			var site = new MirExitSite(source.Block, edge.Target);
			if (!RecordExit(site, edge.ExitedScopes, ref storage, ref backings))
				return false;

			var target = new MirFlowPosition(edge.Target, invocation);
			var transition = new MirFlowTransition(target, edge);
			if (!transitions[source].Contains(transition))
				transitions[source].Add(transition);

			return Enqueue(target, active, owners, storage, registrations, arrayFlow.Follow(edge, arrays, exits[site]), backings);
		}

		bool Enqueue(MirFlowPosition position, ImmutableArray<HirRegionId> active, ImmutableHashSet<MirValueId> owners,
			ImmutableHashSet<HirLocalId> storage, ImmutableHashSet<HirRegionId> registrations,
			MirArrayStateFlow.Snapshot arrays, ImmutableDictionary<HirLocalId, Backing> backings)
		{
			return worklist.TryPropagate(position, new State(active, owners, storage, registrations, arrays, backings));
		}

		// The activation and temporary-owner components must agree at a
		// merge. Availability loses must facts; pending registrations grow
		// as a finite may-set. The generic worklist does not decide these
		// domain-specific equations.
		static State? Join(State previous, State incoming)
		{
			if (!previous.Actions.SequenceEqual(incoming.Actions) || !previous.Owners.SetEquals(incoming.Owners)
				|| !previous.Storage.SetEquals(incoming.Storage) || !SameBackings(previous.Backings, incoming.Backings))
				return null;

			var arrays = previous.Arrays.Join(incoming.Arrays);
			var pending = previous.Pending.Union(incoming.Pending);
			if (previous.Arrays.Equivalent(arrays) && previous.Pending.SetEquals(pending))
				return previous;

			return previous with { Arrays = arrays, Pending = pending };
		}

		// The admitted heap declarations form one backing per activation.
		// Different acquisition phases at the same continuation require
		// a conditional plan rather than a silently published owner.
		static bool SameBackings(ImmutableDictionary<HirLocalId, Backing> first, ImmutableDictionary<HirLocalId, Backing> second)
		{
			return first.Count == second.Count && first.All(pair => second.TryGetValue(pair.Key, out var other)
				&& pair.Value.Reservation == other.Reservation && pair.Value.Published == other.Published
				&& pair.Value.Fields.SetEquals(other.Fields));
		}
	}
	/// <summary>
	/// Exact return origins are not sufficient if an earlier operation
	/// published a descriptor outside the activation. The evaluated
	/// destination must be confined to local value storage; an incomplete
	/// origin or an external referent cannot establish that confinement.
	/// Raw address formation and opaque captures have no retention proof.
	/// </summary>
	private static bool VerifyBackingRetention(MirBody body, MirInstruction instruction, MirReferenceOrigins origins)
	{
		switch (instruction)
		{
			case MirStore store:
				return IsConfinedStore(store.Place, store.Value);

			case MirRebindReference rebind:
				return IsConfinedStore(rebind.Slot, rebind.Value);

			case MirInstallReplacement install:
				return IsConfinedStore(install.Destination, install.Staged);

			case MirDeferRegister registration:
				// Each independent resource is transferred to a distinct action
				// slot. Routing and owner activation verify the matching take
				// and drop; a reference-bearing snapshot is not admitted here.
				return registration.Captures.All(capture => ScalarPrimitiveFacts.IsScalar(body.Locals[capture.Ordinal].Type)
					|| IsIndependentOwner(capture) && registration.Snapshots.Any(snapshot => snapshot.Local == capture && snapshot.Destination.HasValue))
					&& registration.Snapshots.All(snapshot => snapshot.Destination is { } destination
						? IsIndependentOwner(snapshot.Local) && IsIndependentOwner(destination) && !CarriesOrigin(snapshot.Value)
						: ScalarPrimitiveFacts.IsScalar(body.Locals[snapshot.Local.Ordinal].Type));

			case MirStageMove move:
				// Partial moves may leave holes in a captured resource tree.
				// The ordinary slot/field solver proves availability and
				// transports the remaining state; this check only excludes
				// moves that could consume an escaping heap reservation.
				return !move.RuntimeSelected && MirDirectPlace.Resolve(body, move.Source) is { HasDynamicIndex: false } source
					&& IsIndependentOwner(source.Local) && HirDeferOwnerCapture.SupportsTransport(move.Type, body.StorageShapes);

			case MirTakeDeferOwner take:
				return IsIndependentOwner(take.Source);

			case MirHeapInitializeField field:
				// Heap objects admitted by the transfer contract contain
				// scalar payloads, not independently retained descriptors.
				return !CarriesOrigin(field.Value);

			case MirRawAddress or MirRawCast or MirRawDereference or MirRawIndex
				or MirInlineAsm or MirLambda or MirBoundMethodDelegate:
				return false;

			default:
				return true;
		}

		bool IsIndependentOwner(HirLocalId local)
		{
			var storage = body.Locals[local.Ordinal];
			return !storage.IsHeapAllocated && HirDeferOwnerCapture.SupportsTransport(storage.Type, body.StorageShapes);
		}

		bool CarriesOrigin(MirValueId value)
		{
			var operand = (MirValueInstruction)body.Blocks[value.Block.Ordinal].Instructions[value.Ordinal];
			return MirReferenceOrigins.CarriesOrigin(body, operand.Type);
		}

		bool IsConfinedStore(MirPlaceId destination, MirValueId value)
		{
			if (!CarriesOrigin(value))
				return true;

			var targets = origins.Resolve(body, destination);
			return targets is { IsEmpty: false } && targets.All(target =>
				!body.Locals[target.Ordinal].IsHeapAllocated
				&& !body.CaptureSlots.Any(capture => capture.Local == target));
		}
	}

	/// <summary>
	/// An exact backing-transfer body cannot rely on an opaque call
	/// to keep its allocations private. The bounded source contract
	/// permits only closed scalar/borrowed invocations returning void,
	/// scalars or non-retaining scalar/enum Result values, with actual
	/// complete live heap origins for borrowed arguments.
	/// </summary>
	private static bool VerifyBackingTransferCall(MirBody body, MirInstruction instruction, MirReferenceOrigins origins,
		ImmutableHashSet<HirLocalId> heapRoots, MirCallEffects? effects)
	{
		if (instruction is not (MirInvoke or MirNativeInvoke or MirDelegateInvoke or MirOptionalInvoke
			or MirIteratorInvoke or MirIntrinsic or MirConstruct or MirConstructInto or MirBeginConstructorReplacement))
			return true;

		if (instruction is not MirInvoke { Receiver: null } call || effects?.ProvesBackingPreservingCall(body, call) != true)
			return false;

		for (var index = 0; index < call.Arguments.Length; index++)
		{
			var parameter = call.Selection.Signature.Parameters[index];
			if (parameter.PassingMode == HirPassingMode.Value)
				continue;

			if (!origins.Values.TryGetValue(call.Arguments[index], out var origin)
				|| !origin.IsComplete || origin.MayBeExpired || origin.Roots.Count != 1
				|| !origin.Roots.IsSubsetOf(heapRoots) || !origin.RequiredRoots.SetEquals(origin.Roots))
				return false;
		}

		return true;
	}

}
