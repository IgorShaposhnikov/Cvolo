using System.Collections.Immutable;
using Cvolo.Analysis.Dataflow;
using Cvolo.Analysis.HIR;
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
	private sealed record Invocation(MirBlockId Block, HirRegionId Action, Invocation? Parent);

	private readonly record struct Position(MirBlockId Block, Invocation? ActiveInvocation);

	private sealed record State(ImmutableArray<HirRegionId> Actions, ImmutableHashSet<MirValueId> Owners,
		ImmutableHashSet<HirLocalId> Storage, ImmutableHashSet<HirRegionId> Pending, MirArrayStateFlow.Snapshot Arrays);

	/// <summary>
	/// Checks activation independently of any published edge plan.
	/// </summary>
	internal static bool IsValid(MirBody body, IReadOnlyDictionary<HirRegionId, MirScope> scopes)
	{
		return TryAnalyze(body, scopes, out _);
	}

	internal static bool TryAnalyze(MirBody body, IReadOnlyDictionary<HirRegionId, MirScope> scopes,
		out ImmutableDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>> exitCleanup, bool elaborated = false, MirControlFlow? flow = null)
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
		var worklist = new FlowWorklist<Position, State>(Join);
		var visited = new HashSet<MirBlockId>();
		var arrayFlow = new MirArrayStateFlow(body, scopes, elaborated);
		if (!Enqueue(new Position(body.Entry, null), [], ImmutableHashSet<MirValueId>.Empty, parameters, ImmutableHashSet<HirRegionId>.Empty, arrayFlow.Entry()))
			return false;

		while (worklist.TryDequeue(out var position))
		{
			visited.Add(position.Block);
			var block = body.Blocks[position.Block.Ordinal];
			var state = worklist.States[position];
			var active = state.Actions;
			var owners = state.Owners;
			var storage = state.Storage;
			var registrations = state.Pending;
			var arrays = state.Arrays;
			for (var ordinal = 0; ordinal < block.Instructions.Length; ordinal++)
			{
				var instruction = block.Instructions[ordinal];
				if (instruction is MirDeferCaptureAddress capture && position.ActiveInvocation?.Action != capture.Action
					|| instruction is MirTakeDeferOwner take && position.ActiveInvocation?.Action != take.Action)
					return false;

				if (instruction is MirStorageBegin beginStorage && trackedStorage.Contains(beginStorage.Local))
				{
					if (storage.Contains(beginStorage.Local))
						return false;

					storage = storage.Add(beginStorage.Local);
				}

				var consumed = ConsumedOperands(instruction).ToArray();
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

			switch (block.Terminator)
			{
				case MirDeferPending pendingCheck:
					if (!counted.Contains(pendingCheck.Action))
						return false;

					// The finite may-pending fact joins across loop backedges.
					// The runtime test (not this abstraction) selects zero
					// versus one actual registration to consume.
					if (registrations.Contains(pendingCheck.Action)
						&& !Follow(block.Id, pendingCheck.Pending, position.ActiveInvocation, active, owners, storage, registrations, arrays))
						return false;

					if (!Follow(block.Id, pendingCheck.Empty, position.ActiveInvocation, active, owners, storage,
						registrations.Remove(pendingCheck.Action), arrays))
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
							&& !Follow(block.Id, arm.Edge, position.ActiveInvocation, active, owners, storage, registrations, arrays))
							return false;
					}

					if (!Follow(block.Id, dispatch.Empty, position.ActiveInvocation, active, owners, storage,
							registrations.Except(dispatch.Arms.Select(arm => arm.Action)), arrayFlow.ClearDispatchedCaptures(dispatch, arrays)))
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

					var next = new Invocation(block.Id, enter.Action, position.ActiveInvocation);
					if (!Follow(block.Id, enter.Entry, next, active, owners, storage, registrations, arrays))
						return false;

					break;
				}

				case MirResumeCleanup resume:
				{
					if (position.ActiveInvocation is not { } invocation || invocation.Action != resume.Action)
						return false;

					var route = resume.Routes.SingleOrDefault(candidate => candidate.Invocation == invocation.Block);
					if (route is null || !Follow(block.Id, route.Continuation, invocation.Parent, active, owners, storage, registrations, arrays))
						return false;

					break;
				}

				case MirReturn returned:
					if (returned.Value is { } value && !Consume(value, ref owners))
						return false;

					if (!active.IsEmpty || !registrations.IsEmpty || position.ActiveInvocation is not null || !owners.IsEmpty
						|| !arrays.Suspended.IsEmpty
						|| !RecordExit(new MirExitSite(block.Id, null), returned.ExitedScopes, ref storage)
						|| !storage.IsEmpty)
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
						if (!Follow(block.Id, edge, position.ActiveInvocation, active, owners, storage, registrations, arrayFlow.Refine(block.Terminator, edge, arrays)))
							return false;
					}

					break;
			}
		}

		// Availability is checked on the fixed point, not an incomplete
		// predecessor state encountered while visiting a loop or join.
		foreach (var (position, state) in worklist.States)
		{
			var block = body.Blocks[position.Block.Ordinal];
			var arrays = state.Arrays;
			for (var ordinal = 0; ordinal < block.Instructions.Length; ordinal++)
			{
				var consumed = ConsumedOperands(block.Instructions[ordinal]).ToArray();
				if (!arrayFlow.Apply(block, ordinal, consumed, ref arrays, true))
					return false;
			}
		}

		if (dynamicActions.IsEmpty && body.Blocks.Any(block => flow.IsReachable(block.Id) && !visited.Contains(block.Id)))
			return false;

		exitCleanup = exits.Where(pair => !pair.Value.IsEmpty).ToImmutableDictionary();
		return true;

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

		// Exit lists are compared even when empty: the same physical exit
		// must not silently collapse different activation obligations.
		bool RecordExit(MirExitSite site, ImmutableArray<HirRegionId> exited, ref ImmutableHashSet<HirLocalId> storage)
		{
			var obligations = ImmutableArray.CreateBuilder<MirLocalCleanup>();
			foreach (var scope in exited)
			{
				foreach (var local in scopes[scope].OwnedCleanup)
				{
					if (!storage.Contains(local))
						continue;

					obligations.Add(new MirLocalCleanup(local, body.Locals[local.Ordinal].IsHeapAllocated));
					storage = storage.Remove(local);
				}
			}

			var ordered = obligations.ToImmutable();
			if (exits.TryGetValue(site, out var previous))
				return previous.SequenceEqual(ordered);

			exits.Add(site, ordered);
			return true;
		}

		bool Follow(MirBlockId source, MirEdge edge, Invocation? invocation, ImmutableArray<HirRegionId> active,
			ImmutableHashSet<MirValueId> owners, ImmutableHashSet<HirLocalId> storage, ImmutableHashSet<HirRegionId> registrations, MirArrayStateFlow.Snapshot arrays)
		{
			// A lexical activation cannot survive an exit from its owner.
			if (active.Concat(registrations).Any(action => scopes[action].Parent is { } owner && edge.ExitedScopes.Contains(owner)))
				return false;

			foreach (var operand in edge.Arguments)
			{
				if (!Consume(operand, ref owners))
					return false;
			}

			var site = new MirExitSite(source, edge.Target);
			if (!RecordExit(site, edge.ExitedScopes, ref storage))
				return false;

			return Enqueue(new Position(edge.Target, invocation), active, owners, storage, registrations, arrayFlow.Follow(edge, arrays, exits[site]));
		}

		bool Enqueue(Position position, ImmutableArray<HirRegionId> active, ImmutableHashSet<MirValueId> owners,
			ImmutableHashSet<HirLocalId> storage, ImmutableHashSet<HirRegionId> registrations, MirArrayStateFlow.Snapshot arrays)
		{
			return worklist.TryPropagate(position, new State(active, owners, storage, registrations, arrays));
		}

		// The activation and temporary-owner components must agree at a
		// merge. Availability loses must facts; pending registrations grow
		// as a finite may-set. The generic worklist does not decide these
		// domain-specific equations.
		static State? Join(State previous, State incoming)
		{
			if (!previous.Actions.SequenceEqual(incoming.Actions) || !previous.Owners.SetEquals(incoming.Owners)
				|| !previous.Storage.SetEquals(incoming.Storage))
				return null;

			var arrays = previous.Arrays.Join(incoming.Arrays);
			var pending = previous.Pending.Union(incoming.Pending);
			if (previous.Arrays.Equivalent(arrays) && previous.Pending.SetEquals(pending))
				return previous;

			return previous with { Arrays = arrays, Pending = pending };
		}
	}

	/// <summary>
	/// Every owning input of these operations transfers exactly once.
	/// Scalar operands pass through unchanged; branch discriminators and
	/// replacement preparation merely inspect the still-live temporary.
	/// </summary>
	private static IEnumerable<MirValueId> ConsumedOperands(MirInstruction instruction)
	{
		return instruction switch
		{
			MirDeferRegister register => register.Snapshots.Select(snapshot => snapshot.Value),
			MirInitialize initialize => [initialize.Value],
			MirInstallReplacement install => [install.Staged],
			MirConstruct construct => construct.Arguments,
			MirConstructInto construct => construct.Arguments,
			MirDiscardOwner discard => [discard.Value],
			MirStructValue structure => structure.Fields.Select(field => field.Value),
			MirArrayValue array => array.Elements,
			MirTaggedValue { Payload: { } payload } => [payload],
			MirResultValue { Payload: { } payload } => [payload],
			MirResultPayload payload => [payload.Result],
			MirOptionPayload payload => [payload.Option],
			MirInvoke invoke => invoke.Arguments,
			MirDelegateInvoke invoke => invoke.Arguments,
			MirNativeInvoke invoke => invoke.Arguments,
			MirOptionalInvoke invoke => invoke.Arguments,
			MirIntrinsic intrinsic => intrinsic.Arguments,
			_ => []
		};
	}
}
