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
	/// <summary>
	/// Declares the finite invocation-sensitive activation domain.
	/// </summary>
	internal static readonly FlowDomainContract Contract = new(
		"mir.cleanup-activation",
		"MirFlowPosition-keyed action, owner, storage, pending, array and backing facts",
		"Must/may product ordered by conservative information with unknown as top",
		"Empty activation state",
		"Unknown storage, owners, arrays and backings",
		"State Join with must/may intersections and unions",
		"Invocation-sensitive forward transfer with reverse liveness consumption",
		"Clear derived activation facts on a rejected or stale transition",
		"MirCleanupActivationVerifier and value/slot liveness",
		"mir.cleanup-activation.v1");

	/// <summary>
	/// Stores one converged activation state at a flow position.
	/// </summary>
	private sealed record State(ImmutableArray<HirRegionId> Actions, ImmutableHashSet<MirValueId> Owners,
		StorageActivation Storage, ImmutableHashSet<HirRegionId> Pending, MirArrayStateFlow.Snapshot Arrays,
		ImmutableDictionary<HirLocalId, Backing> Backings);

	/// <summary>
	/// A declaration may have executed on only some incoming paths.
	/// Must is always a subset of May; acquisition requires Must, while
	/// beginning another activation requires absence from May.
	/// </summary>
	private sealed record StorageActivation(ImmutableHashSet<HirLocalId> May, ImmutableHashSet<HirLocalId> Must)
	{
		internal bool IsEmpty
		{
			get => May.IsEmpty;
		}

		/// <summary>
		/// Marks one local as active and definitely started on this path.
		/// </summary>
		internal StorageActivation Begin(HirLocalId local)
		{
			return new StorageActivation(May.Add(local), Must.Add(local));
		}

		/// <summary>
		/// Clears one local from both possible and definite activations.
		/// </summary>
		internal StorageActivation End(HirLocalId local)
		{
			return new StorageActivation(May.Remove(local), Must.Remove(local));
		}
	}

	[Flags]
	private enum BackingPhase
	{
		/// <summary>
		/// The reservation has no backing on this path.
		/// </summary>
		Absent = 1,

		/// <summary>
		/// The reservation is acquired but not yet published as a readable value.
		/// </summary>
		Reserved = 2,

		/// <summary>
		/// The reservation is published as a readable value.
		/// </summary>
		Published = 4
	}

	/// <summary>
	/// A single static reservation may be absent, reserved or published
	/// at a join. Formation and ordinary address use require one definite
	/// phase; cleanup can consume the possible phases through its guards.
	/// </summary>
	private sealed record Backing(MirPlaceId Reservation, ImmutableHashSet<int> Fields, BackingPhase Phases = BackingPhase.Reserved)
	{
		internal bool WholeConstructed { get; init; }
		internal bool Published => Phases == BackingPhase.Published;
		internal bool MayBePublished => (Phases & BackingPhase.Published) != 0;
		internal bool MayBeUnpublished => (Phases & BackingPhase.Reserved) != 0;
		internal bool ConditionalBacking => (Phases & BackingPhase.Absent) != 0;
		internal bool ConditionalValue => MayBePublished && !Published;
	}

	/// <summary>
	/// Checks activation independently of any published edge plan.
	/// </summary>
	internal static bool IsValid(MirBody body, IReadOnlyDictionary<HirRegionId, MirScope> scopes)
	{
		return TryAnalyze(body, scopes, out _);
	}

	/// <summary>
	/// Analyzes activation, backing, pending cleanup and storage facts over the
	/// forward flow graph, then checks converged exits and lifetimes.
	/// </summary>
	internal static bool TryAnalyze(MirBody body, IReadOnlyDictionary<HirRegionId, MirScope> scopes,
		out ImmutableDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>> exitCleanup, bool elaborated = false, MirControlFlow? flow = null,
		MirCallEffects? effects = null, Dictionary<MirBlockId, ImmutableArray<MirPlaceId>>? inferredTransfers = null,
		ImmutableHashSet<HirLocalId>? privateReleaseCandidates = null, ImmutableHashSet<MirValueId>? confinedCallLoans = null,
		Dictionary<MirExitSite, ImmutableArray<MirBackingDisposition>>? backingDispositions = null)
	{
		exitCleanup = ImmutableDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>>.Empty;
		flow ??= MirControlFlow.Create(body);
		if (flow is null)
			return false;

		var exits = new Dictionary<MirExitSite, ImmutableArray<MirLocalCleanup>>();
		var dispositions = backingDispositions is null ? null : new Dictionary<MirExitSite, ImmutableArray<MirBackingDisposition>>();
		var trackedStorage = scopes.Values
			.SelectMany(scope => scope.OwnedCleanup)
			.ToImmutableHashSet();

		// Only heap declarations with no addressed or captured use can
		// currently have mixed storage or reservation activation. The source
		// cleanup adapter requires atomic publication; private queries check
		// this at each converged selected exit.
		var conditionalOwners = new HashSet<HirLocalId>();
		if (!body.AllowsUnsafe && scopes.Values.All(scope => !scope.IsUnsafe))
		{
			conditionalOwners.UnionWith(body.Locals
				.Where(local => local.IsHeapAllocated)
				.Select(local => local.Id));

			foreach (var instruction in body.Blocks.SelectMany(block => block.Instructions))
			{
				switch (instruction)
				{
					case MirLocalAddress address:
						conditionalOwners.Remove(address.Local);

						break;

					case MirDeferCaptureAddress capture:
						conditionalOwners.Remove(capture.Local);

						break;

					case MirInitialize initialize:
						conditionalOwners.Remove(initialize.Local);

						break;

					case MirTakeDeferOwner take:
						conditionalOwners.Remove(take.Source);

						break;

					case MirIteratorInvoke iterator:
						conditionalOwners.Remove(iterator.Iterator);

						break;

					case MirFormatSink { Receiver: { } receiver }:
						conditionalOwners.Remove(receiver);

						break;

					case MirDeferRegister registration:
						conditionalOwners.ExceptWith(registration.Captures);
						foreach (var snapshot in registration.Snapshots)
						{
							conditionalOwners.Remove(snapshot.Local);
							if (snapshot.Destination is { } destination)
							{
								conditionalOwners.Remove(destination);
							}
						}

						break;
				}
			}
		}

		var parameters = body.Locals
			.Where(local => local.IsParameter && trackedStorage.Contains(local.Id))
			.Select(local => local.Id)
			.ToImmutableHashSet();
		var counted = body.CleanupActions
			.Where(action => action.IsCounted)
			.Select(action => action.Scope)
			.ToImmutableHashSet();
		var stacked = body.CleanupActions
			.Where(action => action.IsStacked)
			.Select(action => action.Scope)
			.ToImmutableHashSet();
		var dynamicActions = counted.Union(stacked);
		var worklist = new FlowWorklist<MirFlowPosition, State>(Join);
		var transitions = new Dictionary<MirFlowPosition, List<MirFlowTransition>>();
		var visited = new HashSet<MirBlockId>();
		var exactBackingTransfer = body.Blocks.Any(block => block.Terminator is MirReturn { HasExactBackingSelection: true } or MirReturn { TransferredBackings.IsEmpty: false });
		var arrayFlow = new MirArrayStateFlow(body, scopes, elaborated, effects, privateReleaseCandidates is null ? null : confinedCallLoans);
		var declaredStorage = body.Blocks
			.SelectMany(block => block.Instructions
				.OfType<MirStorageBegin>()
				.Select(begin => (begin.Local, Scope: block.Scope)))
			.ToLookup(declaration => declaration.Local, declaration => declaration.Scope);
		var entryPosition = new MirFlowPosition(body.Entry, null);
		if (!Enqueue(
			entryPosition,
			[],
			ImmutableHashSet<MirValueId>.Empty,
			new StorageActivation(parameters, parameters),
			ImmutableHashSet<HirRegionId>.Empty,
			arrayFlow.Entry(),
			ImmutableDictionary<HirLocalId, Backing>.Empty))
		{
			return false;
		}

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

				if (instruction is MirDeferCaptureAddress capture)
				{
					if (position.ActiveInvocation?.Action != capture.Action)
						return false;
				}
				else if (instruction is MirTakeDeferOwner take)
				{
					if (position.ActiveInvocation?.Action != take.Action)
						return false;
				}

				if (!BeginStorage(instruction, ref storage))
					return false;

				if (!ApplyBacking(block, ordinal, storage, ref backings))
					return false;

				var consumed = MirOperandUses.Consumed(instruction).ToArray();
				if (ordinal == block.Instructions.Length - 1)
				{
					beforeLast = arrays;
				}

				arrayFlow.Apply(block, ordinal, consumed, ref arrays, false);
				foreach (var operand in consumed)
				{
					if (!Consume(operand, ref owners))
						return false;
				}

				if (instruction is MirBeginReplacement begin && !AvailableOwner(begin.Staged, owners))
					return false;

				if (instruction is MirValueInstruction)
				{
					var identity = new MirValueId(block.Id, ordinal);
					if (owners.Contains(identity))
						return false;

					if (IsOwnedOperand(identity))
					{
						owners = owners.Add(identity);
					}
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
					if (registrations.Contains(pendingCheck.Action))
					{
						if (!Follow(position, pendingCheck.Pending, position.ActiveInvocation, active, owners, storage,
							registrations, arrays, backings))
						{
							return false;
						}
					}

					if (!Follow(position, pendingCheck.Empty, position.ActiveInvocation, active, owners, storage,
						registrations.Remove(pendingCheck.Action), arrayFlow.ClearPendingCaptures([pendingCheck.Action], arrays), backings))
					{
						return false;
					}

					break;

				case MirDeferDispatch dispatch:
					// Pending is a finite may-set, not the runtime stack.
					// The dispatch itself selects only the actual top. The
					// verifier explores all possibly pending actions, and only
					// the empty edge discharges the entire owner's may-set.
					if (dispatch.Owner != block.Scope)
						return false;

					if (dispatch.Arms.Any(arm => !stacked.Contains(arm.Action)))
						return false;

					foreach (var arm in dispatch.Arms)
					{
						if (!registrations.Contains(arm.Action))
							continue;

						if (!Follow(position, arm.Edge, position.ActiveInvocation, active, owners, storage,
							registrations, arrays, backings))
						{
							return false;
						}
					}

					if (!Follow(position, dispatch.Empty, position.ActiveInvocation, active, owners, storage,
							registrations.Except(dispatch.Arms.Select(arm => arm.Action)), arrayFlow.ClearDispatchedCaptures(dispatch, arrays), backings))
					{
						return false;
					}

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
						if (position.ActiveInvocation is not { } invocation)
							return false;

						if (invocation.Action != resume.Action)
							return false;

						var route = resume.Routes.SingleOrDefault(candidate => candidate.Invocation == invocation.Block);
						if (route is null)
							return false;

						if (!Follow(position, route.Continuation, invocation.Parent, active, owners, storage,
							registrations, arrays, backings))
						{
							return false;
						}

						break;
					}

				case MirReturn returned:
					if (returned.Value is { } value && !Consume(value, ref owners))
						return false;

					// Terminal blocks have no successor state to propagate.
					// Resolve their backing disposition only after convergence,
					// from the actual evaluated result and active reservations.
					if (!active.IsEmpty)
						return false;

					if (!registrations.IsEmpty)
						return false;

					if (position.ActiveInvocation is not null)
						return false;

					if (!owners.IsEmpty)
						return false;

					if (!arrays.Suspended.IsEmpty)
						return false;

					break;

				case MirTrap:
					// Fatal termination has no normal unwinding obligation.
					break;

				default:
					if (block.Terminator is MirResultBranch branch)
					{
						if (!AvailableOwner(branch.Result, owners))
							return false;
					}
					else if (block.Terminator is MirOptionBranch option)
					{
						if (!AvailableOwner(option.Option, owners))
							return false;
					}

					foreach (var edge in MirControlFlow.Successors(block.Terminator))
					{
						if (!Follow(position, edge, position.ActiveInvocation, active, owners, storage, registrations,
							arrayFlow.Refine(block.Terminator, edge, arrays, beforeLast), backings))
						{
							return false;
						}
					}

					break;
			}
		}

		// Availability and known stack expiration are checked on the fixed
		// point, not an incomplete predecessor state encountered at a join.
		var localStorage = body.Locals
			.Select(local => local.Id)
			.ToImmutableHashSet();
		var valueLiveness = MirValueLiveness.Analyze(body, transitions);
		var slotLiveness = MirReferenceSlotLiveness.Analyze(body, transitions);
		var capturedRoots = MirCapturedLoanVerifier.CapturedRoots(body);

		// A complete plan may use the same isolation proof as a partial
		// release, but it must protect every heap backing in the body.
		// The exact return selection and activation checks remain separate.
		var isolatedBackings = privateReleaseCandidates;
		if (isolatedBackings is null && exactBackingTransfer && !body.AllowsUnsafe)
		{
			if (body.Scopes.All(scope => !scope.IsUnsafe))
			{
				isolatedBackings = body.Locals
					.Where(local => local.IsHeapAllocated)
					.Select(local => local.Id)
					.ToImmutableHashSet();
			}
		}

		foreach (var (position, state) in worklist.States)
		{
			var block = body.Blocks[position.Block.Ordinal];
			var arrays = state.Arrays;
			var storage = state.Storage;
			var backings = state.Backings;
			var checksLifetime = !body.AllowsUnsafe
				&& !MirScopeTransitions.ExitPath(scopes, block.Scope).Any(scope => scopes[scope].IsUnsafe);
			for (var ordinal = 0; ordinal < block.Instructions.Length; ordinal++)
			{
				var instruction = block.Instructions[ordinal];
				if (checksLifetime)
				{
					if (arrays.Origins.HasExpiredUse(body, MirOperandUses.Values(body, instruction)))
						return false;

					if (!MirCapturedLoanVerifier.VerifyCallRetention(body, instruction, arrays.Origins, capturedRoots, effects))
						return false;
				}

				if (checksLifetime && instruction is MirBorrow { CapturesIndex: true } borrow)
				{
					if (!MirCapturedLoanVerifier.IsValid(body, flow, position, ordinal, borrow, arrays.Origins,
						valueLiveness.Before(position, ordinal + 1), slotLiveness.Before(position, ordinal + 1)))
					{
						return false;
					}
				}

				if (exactBackingTransfer)
				{
					var preservesBacking = VerifyBackingTransferCall(body, instruction, arrays.Origins, effects, backings.IsEmpty, isolatedBackings);
					var privateBoundary = IsPrivateBoundaryCall(instruction, arrays.Origins);
					if (!preservesBacking && !privateBoundary)
						return false;

					if (!VerifyBackingRetention(body, instruction, arrays.Origins, isolatedBackings))
						return false;
				}

				// Replay the converged activation on every position, including
				// ordinary nonterminal exits. Calls observe the state before
				// this instruction; exit receipts observe its resulting state.
				if (!BeginStorage(instruction, ref storage))
					return false;

				if (!ApplyBacking(block, ordinal, storage, ref backings))
					return false;

				var consumed = MirOperandUses.Consumed(instruction).ToArray();
				if (!arrayFlow.Apply(block, ordinal, consumed, ref arrays, true))
					return false;

				if (privateReleaseCandidates is not null && arrays.Origins.ExposedStorage.Overlaps(privateReleaseCandidates))
					return false;
			}

			if (block.Terminator is MirReturn returned)
			{
				if (returned.Value is { } result && !arrayFlow.CanTransportWholeStruct(result, arrays.Values))
					return false;

				var requiresExact = exactBackingTransfer
					|| body.StorageShapes.GetValueOrDefault(body.Signature.ReturnType) is HirOptionShape { IsNpo: true };
				if (!RecordReturnExit(block, returned, arrays.Origins, requiresExact, checksLifetime, ref storage, ref backings))
					return false;
			}

			if (checksLifetime && arrays.Origins.HasExpiredUse(body, MirOperandUses.Values(body, block.Terminator)))
				return false;

			// Worklist transitions use provisional local obligations. Only
			// converged receipts are compared across physical exit sites.
			foreach (var transition in transitions[position])
			{
				var edge = transition.Edge;
				var exitStorage = storage;
				var exitBackings = backings;
				var escaping = EscapingHeapOwners(body, arrays.Origins, declaredStorage, edge.ExitedScopes, edge.Arguments);
				if (!RecordExit(new MirExitSite(block.Id, edge.Target), edge.ExitedScopes,
					ref exitStorage, ref exitBackings, out _, escaping: escaping))
				{
					return false;
				}
			}
		}

		// Backward uses are solved over the same reachable positions, with
		// the invocation-specific edges discovered by the forward analysis.
		// A consumed temporary must have no ordinary future use.
		if (!MirValueLiveness.VerifyTransfers(body, transitions, IsOwnedOperand, valueLiveness))
			return false;

		if (dynamicActions.IsEmpty && body.Blocks.Any(block => flow.IsReachable(block.Id) && !visited.Contains(block.Id)))
			return false;

		// A release-only query never selects a noncandidate heap backing.
		// Preserve independent value destruction at lexical exits and selected
		// heap backing releases. A release-only query never selects a
		// noncandidate heap backing or grants cleanup authority beyond the
		// obligations computed for exited scopes.
		if (privateReleaseCandidates is not null)
		{
			exitCleanup = exits.ToImmutableDictionary(
				pair => pair.Key,
				pair => pair.Value
					.Where(RetainsExitCleanup)
					.ToImmutableArray());

			// <summary>
			// Keeps an owner that is a private release candidate.
			// </summary>
			bool IsPrivateRelease(MirLocalCleanup owner)
			{
				return owner.ReleasesBacking && owner.DestroysValue && privateReleaseCandidates.Contains(owner.Local);
			}

			// <summary>
			// Keeps private release candidates together with value-destroying
			// owners that do not release backing.
			// </summary>
			bool RetainsExitCleanup(MirLocalCleanup owner)
			{
				if (IsPrivateRelease(owner))
					return true;

				return !owner.ReleasesBacking && owner.DestroysValue;
			}
		}
		else
		{
			exitCleanup = exits
				.Where(pair => !pair.Value.IsEmpty)
				.ToImmutableDictionary();
		}

		if (backingDispositions is not null && dispositions is not null)
		{
			foreach (var (site, owners) in dispositions)
			{
				backingDispositions.Add(site, owners);
			}
		}

		return true;

		// <summary>
		// Checks whether an instruction is an admitted private backing boundary.
		// </summary>
		bool IsPrivateBoundaryCall(MirInstruction candidate, MirReferenceOrigins candidateOrigins)
		{
			if (privateReleaseCandidates is null)
				return false;

			if (effects is null)
				return false;

			if (candidate is not MirInvoke call)
				return false;

			return effects.IsPrivateBackingBoundary(body, call, candidateOrigins, privateReleaseCandidates);
		}

		// <summary>
		// The selected source transfer is a claim to verify, not the
		// authority for excluding an owner from cleanup. Resolve complete
		// may/must origins to the currently published reservation at this
		// fixed-point position, then compare the claim and discharge the
		// complement in the ordinary lexical order.
		// </summary>
		bool RecordReturnExit(MirBlock block, MirReturn returned, MirReferenceOrigins origins, bool requiresExact,
			bool checksLifetime, ref StorageActivation storage, ref ImmutableDictionary<HirLocalId, Backing> backings)
		{
			var activeBackings = dispositions is null ? null : backings;
			ImmutableHashSet<HirLocalId>? transferred = null;
			if (privateReleaseCandidates is not null)
			{
				// Candidates have no exposed backing in the checked graph.
				// The return need not resolve to one exact noncandidate owner.
				// Never turn its uncertainty into a transfer or release claim.
				if (returned.Value is not { } result)
					return false;

				if (!requiresExact && !body.PrivateBackingRelease)
					return false;

				if (origins.Values.TryGetValue(result, out var known))
				{
					if (known.MayBeExpired)
						return false;

					if (known.Roots.Overlaps(privateReleaseCandidates))
						return false;
				}

				backings = backings.RemoveRange(backings.Keys.Where(local => !privateReleaseCandidates.Contains(local)));
			}
			else if (returned.Value is { } value && requiresExact)
			{
				var roots = ImmutableHashSet<HirLocalId>.Empty;
				if (MirReferenceOrigins.CarriesOrigin(body, body.Signature.ReturnType))
				{
					if (!origins.Values.TryGetValue(value, out var origin))
						return false;

					if (!origin.HasCompleteBackingOrigins)
						return false;

					if (origin.MayBeExpired)
						return false;

					if (!origin.RequiredRoots.SetEquals(origin.Roots))
						return false;

					roots = origin.Roots;
				}

				var selected = new HashSet<MirPlaceId>();
				foreach (var root in roots)
				{
					if (!storage.Must.Contains(root))
						return false;

					if (!backings.TryGetValue(root, out var backing))
						return false;

					if (!backing.Published)
						return false;

					if (!TryGetBacking(backing.Reservation, backings, out var owner, out _))
						return false;

					if (owner.Local != root)
						return false;

					if (owner.Kind != HirHeapKind.Object)
						return false;

					if (IsOwned(owner.Type))
						return false;

					selected.Add(backing.Reservation);
				}

				if (inferredTransfers is not null)
				{
					var selectedBackings = backings;
					var ordered = roots
						.OrderBy(root => root.Ordinal)
						.Select(root => selectedBackings[root].Reservation)
						.ToImmutableArray();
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
					return false;

				transferred = roots;
				backings = backings.RemoveRange(roots);
			}
			else
			{
				if (!returned.TransferredBackings.IsEmpty)
					return false;

				if (returned.Value is { } ordinary)
				{
					if (checksLifetime && !origins.CanReturn(ordinary, localStorage))
						return false;
				}
			}

			var recorded = RecordExit(
				new MirExitSite(block.Id, null),
				returned.ExitedScopes,
				ref storage,
				ref backings,
				out _,
				activeBackings,
				transferred,
				EscapingHeapOwners(body, returned, origins));
			if (!recorded)
				return false;

			if (!storage.IsEmpty)
				return false;

			return backings.IsEmpty;
		}

		// <summary>
		// Checks whether a type is owned under the graph storage shapes.
		// </summary>
		bool IsOwned(TypeIdentity type)
		{
			return MirTypeContracts.IsOwned(type, body.StorageShapes);
		}

		// <summary>
		// Checks whether an evaluated value instruction produces an owned
		// temporary that must be consumed.
		// </summary>
		bool IsOwnedOperand(MirValueId id)
		{
			if (body.Blocks[id.Block.Ordinal].Instructions[id.Ordinal] is not MirValueInstruction value)
				return false;

			if (!IsOwned(value.Type))
				return false;

			// Reading stored storage borrows its current contents; it does not
			// create a new owning value. Static string literals also carry no
			// allocation to release, so they do not participate as temporaries.
			if (value is MirRead)
				return false;

			// Tagged payload extraction for observation borrows the selected
			// contents; ownership remains with the containing owner.
			if (value is MirResultPayload or MirOptionPayload or MirPatternPayload)
				return false;

			return value is not MirStringConstant;
		}

		// <summary>
		// Checks that an owned result is still present in the active owners.
		// </summary>
		bool AvailableOwner(MirValueId id, ImmutableHashSet<MirValueId> owners)
		{
			return !IsOwnedOperand(id) || owners.Contains(id);
		}

		// <summary>
		// Consumes one owned result from the active owners.
		// </summary>
		bool Consume(MirValueId id, ref ImmutableHashSet<MirValueId> owners)
		{
			if (!IsOwnedOperand(id))
				return true;

			if (!owners.Contains(id))
				return false;

			owners = owners.Remove(id);

			return true;
		}

		// <summary>
		// Begins a tracked declaration only if no incoming activation remains.
		// The same transition is checked after convergence.
		// </summary>
		bool BeginStorage(MirInstruction instruction, ref StorageActivation storage)
		{
			if (instruction is not MirStorageBegin begin || !trackedStorage.Contains(begin.Local))
				return true;

			if (storage.May.Contains(begin.Local))
				return false;

			storage = storage.Begin(begin.Local);

			return true;
		}

		// <summary>
		// Checks acquisition and formation of the current activation.
		// Incomplete scalar formation owns backing but not a readable value.
		// </summary>
		bool ApplyBacking(MirBlock block, int ordinal, StorageActivation storage,
			ref ImmutableDictionary<HirLocalId, Backing> backings)
		{
			switch (block.Instructions[ordinal])
			{
				case MirHeapReserve reserve:
					{
						if (!storage.Must.Contains(reserve.Local) || backings.ContainsKey(reserve.Local))
							return false;

						backings = backings.Add(reserve.Local, new Backing(new MirPlaceId(block.Id, ordinal), ImmutableHashSet<int>.Empty));

						break;
					}

				case MirHeapInitializeField field:
					{
						if (!TryGetBacking(field.Allocation, backings, out var owner, out var backing))
							return false;

						if (backing.Phases != BackingPhase.Reserved)
							return false;

						if (backing.Fields.Contains(field.FieldOrdinal))
							return false;

						backings = backings.SetItem(owner.Local, backing with { Fields = backing.Fields.Add(field.FieldOrdinal) });

						break;
					}

				case MirHeapPublish publish:
					{
						if (!TryGetBacking(publish.Allocation, backings, out var owner, out var backing))
							return false;

						if (backing.Phases != BackingPhase.Reserved)
							return false;

						if (owner.Kind == HirHeapKind.Object)
						{
							if (body.StorageShapes.GetValueOrDefault(owner.Type) is HirStructShape structure)
							{
								if (backing.Fields.Count != structure.Fields.Length && !backing.WholeConstructed)
									return false;
							}
						}

						backings = backings.SetItem(owner.Local, backing with { Phases = BackingPhase.Published });

						break;
					}

				case MirConstruct construct when TryGetBacking(construct.Destination, backings, out var constructedOwner, out var constructedBacking):
					if (constructedOwner.Kind != HirHeapKind.Object || constructedBacking.Phases != BackingPhase.Reserved)
						return false;

					backings = backings.SetItem(constructedOwner.Local, constructedBacking with { WholeConstructed = true });

					break;

				case MirLocalAddress address when body.Locals[address.Local.Ordinal].IsHeapAllocated:
					if (!backings.TryGetValue(address.Local, out var current))
						return false;

					if (!current.Published)
						return false;

					break;
			}

			return true;
		}

		// <summary>
		// Resolves the active backing and owning reservation for a static
		// reservation site after checking revision and bounds.
		// </summary>
		bool TryGetBacking(MirPlaceId reservation, ImmutableDictionary<HirLocalId, Backing> backings,
			out MirHeapReserve owner, out Backing backing)
		{
			owner = null!;
			backing = null!;
			if (!ReferenceEquals(reservation.Block.Revision, body.Revision))
				return false;

			if (reservation.Block.Ordinal < 0 || reservation.Block.Ordinal >= body.Blocks.Length)
				return false;

			if (reservation.Ordinal < 0)
				return false;

			var instructions = body.Blocks[reservation.Block.Ordinal].Instructions;
			if (reservation.Ordinal >= instructions.Length)
				return false;

			if (instructions[reservation.Ordinal] is not MirHeapReserve reserve)
				return false;

			if (!backings.TryGetValue(reserve.Local, out var active))
				return false;

			if (active.Reservation != reservation)
				return false;

			owner = reserve;
			backing = active;

			return true;
		}

		// <summary>
		// Exit lists are compared even when empty: the same physical exit
		// must not silently collapse different activation obligations.
		// </summary>
		bool RecordExit(MirExitSite site, ImmutableArray<HirRegionId> exited, ref StorageActivation storage,
			ref ImmutableDictionary<HirLocalId, Backing> backings, out ImmutableArray<MirLocalCleanup> ordered,
			ImmutableDictionary<HirLocalId, Backing>? terminalBackings = null, ImmutableHashSet<HirLocalId>? transferred = null,
			ImmutableHashSet<HirLocalId>? escaping = null, bool record = true)
		{
			ordered = [];
			var obligations = ImmutableArray.CreateBuilder<MirLocalCleanup>();
			var ownerDispositions = !record || dispositions is null ? null : ImmutableArray.CreateBuilder<MirBackingDisposition>();
			foreach (var scope in exited)
			{
				foreach (var local in scopes[scope].OwnedCleanup)
				{
					if (!storage.May.Contains(local))
						continue;

					storage = storage.End(local);
					var heap = body.Locals[local.Ordinal].IsHeapAllocated;

					// Partial source cleanup can guard only an atomically published backing.
					// Reject a selected reserved prefix after convergence, never while
					// propagating an incomplete predecessor state.
					if (record && heap && privateReleaseCandidates?.Contains(local) == true)
					{
						if ((terminalBackings ?? backings).TryGetValue(local, out var selectedBacking))
						{
							if (!selectedBacking.MayBePublished || selectedBacking.MayBeUnpublished)
								return false;
						}
					}

					if (heap && privateReleaseCandidates is null && escaping?.Contains(local) == true)
					{
						if (transferred?.Contains(local) != true)
						{
							backings = backings.Remove(local);
							continue;
						}
					}

					if (ownerDispositions is not null && heap)
					{
						if ((terminalBackings ?? backings).TryGetValue(local, out var active))
						{
							MirBackingDispositionKind kind;
							if (privateReleaseCandidates is not null)
							{
								kind = privateReleaseCandidates.Contains(local)
									? MirBackingDispositionKind.Release : MirBackingDispositionKind.Unresolved;
							}
							else if (transferred?.Contains(local) == true)
							{
								kind = MirBackingDispositionKind.Transfer;
							}
							else
							{
								if (!backings.ContainsKey(local))
									return false;

								kind = MirBackingDispositionKind.Release;
							}

							ownerDispositions.Add(new MirBackingDisposition(local, active.Reservation, kind)
							{
								ConditionalBacking = active.ConditionalBacking,
								ConditionalValue = active.ConditionalValue,
								MayBeUnpublished = active.MayBeUnpublished
							});
						}
					}

					if (heap && !backings.ContainsKey(local))
						continue;

					obligations.Add(new MirLocalCleanup(local, heap)
					{
						DestroysValue = !heap || backings[local].MayBePublished,
						ConditionalBacking = heap && backings[local].ConditionalBacking,
						ConditionalValue = heap && backings[local].ConditionalValue,
						MayBeUnpublished = heap && backings[local].MayBeUnpublished
					});
					backings = backings.Remove(local);
				}
			}

			ordered = obligations.ToImmutable();
			if (!record)
				return true;

			if (ownerDispositions is not null)
			{
				var selected = ownerDispositions.ToImmutable();
				if (dispositions!.TryGetValue(site, out var prior))
				{
					if (!prior.SequenceEqual(selected))
						return false;
				}
				else
				{
					dispositions.Add(site, selected);
				}
			}

			if (exits.TryGetValue(site, out var previous))
				return previous.SequenceEqual(ordered);

			exits.Add(site, ordered);

			return true;
		}

		// <summary>
		// Propagates one edge state after consuming edge arguments and recording
		// the lexical exit obligations for the edge.
		// </summary>
		bool Follow(MirFlowPosition source, MirEdge edge, MirCleanupInvocation? invocation, ImmutableArray<HirRegionId> active,
			ImmutableHashSet<MirValueId> owners, StorageActivation storage, ImmutableHashSet<HirRegionId> registrations,
			MirArrayStateFlow.Snapshot arrays, ImmutableDictionary<HirLocalId, Backing> backings)
		{
			// A lexical activation cannot survive an exit from its owner.
			if (active
				.Concat(registrations)
				.Any(action => scopes[action].Parent is { } owner && edge.ExitedScopes.Contains(owner)))
			{
				return false;
			}

			foreach (var operand in edge.Arguments)
			{
				if (!Consume(operand, ref owners))
					return false;
			}

			var site = new MirExitSite(source.Block, edge.Target);
			var escaping = EscapingHeapOwners(body, arrays.Origins, declaredStorage, edge.ExitedScopes, edge.Arguments);
			if (!RecordExit(site, edge.ExitedScopes, ref storage, ref backings, out var obligations, escaping: escaping, record: false))
				return false;

			var target = new MirFlowPosition(edge.Target, invocation);
			var transition = new MirFlowTransition(target, edge);
			if (!transitions[source].Contains(transition))
			{
				transitions[source].Add(transition);
			}

			return Enqueue(target, active, owners, storage, registrations, arrayFlow.Follow(edge, arrays, obligations), backings);
		}

		// <summary>
		// Queues one state for propagation into the worklist join.
		// </summary>
		bool Enqueue(MirFlowPosition position, ImmutableArray<HirRegionId> active, ImmutableHashSet<MirValueId> owners,
			StorageActivation storage, ImmutableHashSet<HirRegionId> registrations,
			MirArrayStateFlow.Snapshot arrays, ImmutableDictionary<HirLocalId, Backing> backings)
		{
			return worklist.TryPropagate(position, new State(active, owners, storage, registrations, arrays, backings));
		}

		// <summary>
		// Action stacks and temporary owners still agree exactly.
		// Non-addressed heap declarations may have mixed activation;
		// their reservation phases remain separate from storage lifetime.
		// </summary>
		State? Join(State previous, State incoming)
		{
			if (!previous.Actions.SequenceEqual(incoming.Actions))
				return null;

			if (!previous.Owners.SetEquals(incoming.Owners))
				return null;

			if (MergeStorage(previous.Storage, incoming.Storage) is not { } storage)
				return null;

			if (MergeBackings(previous.Backings, incoming.Backings) is not { } backings)
				return null;

			var arrays = previous.Arrays.Join(incoming.Arrays);
			var pending = previous.Pending.Union(incoming.Pending);
			if (previous.Arrays.Equivalent(arrays) && previous.Pending.SetEquals(pending))
			{
				if (ReferenceEquals(previous.Storage, storage) && ReferenceEquals(previous.Backings, backings))
					return previous;
			}

			return previous with { Arrays = arrays, Pending = pending, Storage = storage, Backings = backings };
		}

		// <summary>
		// Preserves possible declarations and intersects definite ones.
		// Ordinary value owners and addressed heap slots still require
		// identical activation on every incoming path.
		// </summary>
		StorageActivation? MergeStorage(StorageActivation previous, StorageActivation incoming)
		{
			if (!previous.May.SymmetricExcept(incoming.May).IsSubsetOf(conditionalOwners))
				return null;

			if (!previous.Must.SymmetricExcept(incoming.Must).IsSubsetOf(conditionalOwners))
				return null;

			var may = previous.May.Union(incoming.May);
			var must = previous.Must.Intersect(incoming.Must);
			if (previous.May.SetEquals(may) && previous.Must.SetEquals(must))
				return previous;

			return new StorageActivation(may, must);
		}

		// <summary>
		// Joins phases for one static reservation. Missing entries denote
		// absent backing, not another allocation. Two reserved prefixes
		// with different initialized fields cannot resume formation.
		// </summary>
		ImmutableDictionary<HirLocalId, Backing>? MergeBackings(ImmutableDictionary<HirLocalId, Backing> first,
			ImmutableDictionary<HirLocalId, Backing> second)
		{
			var result = first;
			foreach (var local in first.Keys.Union(second.Keys))
			{
				var left = first.GetValueOrDefault(local);
				var right = second.GetValueOrDefault(local);
				if (left is not null && right is not null && left.Reservation == right.Reservation)
				{
					if (left.Phases == right.Phases && left.WholeConstructed == right.WholeConstructed)
					{
						if (left.Fields.SetEquals(right.Fields))
							continue;
					}
				}

				if (!conditionalOwners.Contains(local))
					return null;

				if (left is not null && right is not null && left.Reservation != right.Reservation)
					return null;

				var phases = (left?.Phases ?? BackingPhase.Absent) | (right?.Phases ?? BackingPhase.Absent);
				var fields = left?.Fields ?? right!.Fields;
				if (left is not null && right is not null)
				{
					if ((phases & BackingPhase.Published) == 0 && !left.Fields.SetEquals(right.Fields))
						return null;

					fields = fields.Intersect(right.Fields);
				}

				var backing = left ?? right!;
				if (left is null || left.Phases != phases || !left.Fields.SetEquals(fields))
				{
					result = result.SetItem(local, backing with { Phases = phases, Fields = fields });
				}
			}

			return result;
		}
	}
	/// <summary>
	/// Heap owners reachable from a return value or from storage and edge
	/// values that survive a lexical scope exit escape that activation.
	/// Their references remain valid after the allocation scope ends, so
	/// they receive no lexical release on that exit.
	/// </summary>
	private static ImmutableHashSet<HirLocalId> EscapingHeapOwners(MirBody body, MirReferenceOrigins origins,
		ILookup<HirLocalId, HirRegionId> declaredStorage, ImmutableArray<HirRegionId> exited, ImmutableArray<MirValueId> edgeValues)
	{
		var heapOwners = body.Locals
			.Where(local => local.IsHeapAllocated)
			.Select(local => local.Id)
			.ToHashSet();
		if (heapOwners.Count == 0 || exited.IsEmpty)
			return ImmutableHashSet<HirLocalId>.Empty;

		var exitedScopes = exited.ToHashSet();
		var seeds = ImmutableHashSet.CreateBuilder<HirLocalId>();
		foreach (var (local, fact) in origins.Locals)
		{
			if (declaredStorage[local].Any(exitedScopes.Contains))
				continue;

			// The local's own identity is its storage root, not a reference
			// escaping into other storage. Only nested dependencies can keep
			// an owner alive after its lexical slot ends.
			seeds.UnionWith(fact.Roots.Remove(local));
		}

		seeds.UnionWith(origins.ValueRoots(edgeValues));
		if (seeds.Count == 0)
			return ImmutableHashSet<HirLocalId>.Empty;

		var escaping = ImmutableHashSet.CreateBuilder<HirLocalId>();
		var visited = new HashSet<HirLocalId>();
		var work = new Queue<HirLocalId>();
		foreach (var root in seeds)
		{
			if (visited.Add(root))
			{
				work.Enqueue(root);
			}
		}

		while (work.TryDequeue(out var local))
		{
			if (!heapOwners.Contains(local))
				continue;

			escaping.Add(local);
			if (!origins.Locals.TryGetValue(local, out var contents))
				continue;

			foreach (var root in contents.Roots)
			{
				if (visited.Add(root))
				{
					work.Enqueue(root);
				}
			}
		}

		return escaping.ToImmutable();
	}

	/// <summary>
	/// Finds heap owners reachable from a returned value that escape the
	/// current activation.
	/// </summary>
	private static ImmutableHashSet<HirLocalId> EscapingHeapOwners(MirBody body, MirReturn returned, MirReferenceOrigins origins)
	{
		if (returned.Value is not { } value || !origins.Values.TryGetValue(value, out var fact))
			return ImmutableHashSet<HirLocalId>.Empty;

		var heapOwners = body.Locals
			.Where(local => local.IsHeapAllocated)
			.Select(local => local.Id)
			.ToHashSet();
		if (heapOwners.Count == 0)
			return ImmutableHashSet<HirLocalId>.Empty;

		var escaping = ImmutableHashSet.CreateBuilder<HirLocalId>();
		var visited = new HashSet<HirLocalId>();
		var work = new Queue<HirLocalId>();
		foreach (var root in fact.Roots)
		{
			if (visited.Add(root))
			{
				work.Enqueue(root);
			}
		}

		while (work.TryDequeue(out var local))
		{
			if (!heapOwners.Contains(local))
				continue;

			escaping.Add(local);
			if (!origins.Locals.TryGetValue(local, out var contents))
				continue;

			foreach (var root in contents.Roots)
			{
				if (visited.Add(root))
				{
					work.Enqueue(root);
				}
			}
		}

		return escaping.ToImmutable();
	}

	/// <summary>
	/// Exact return origins are not sufficient if an earlier operation
	/// published a descriptor outside the activation. The evaluated
	/// destination must be confined to local value storage; an incomplete
	/// origin or an external referent cannot establish that confinement.
	/// Raw address formation and opaque captures have no retention proof.
	/// </summary>
	private static bool VerifyBackingRetention(MirBody body, MirInstruction instruction, MirReferenceOrigins origins, ImmutableHashSet<HirLocalId>? isolatedBackings)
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
				return IsValidDeferRegistration(registration);

			case MirStageMove move:
				// Partial moves may leave holes in a captured resource tree.
				// The ordinary slot/field solver proves availability and
				// transports the remaining state; this check only excludes
				// moves that could consume an escaping heap reservation.
				return IsValidStageMove(move);

			case MirTakeDeferOwner take:
				return IsIndependentOwner(take.Source);

			case MirHeapInitializeField field:
				// Heap formation admits complete detached fields, not
				// independent owned values or retained descriptors.
				var fieldValue = (MirValueInstruction)body.Blocks[field.Value.Block.Ordinal].Instructions[field.Value.Ordinal];
				if (!HirCopyableCallValue.SupportsHeapStorage(fieldValue.Type, body.StorageShapes))
					return false;

				if (!CarriesOrigin(field.Value))
					return true;

				if (fieldValue is MirFormDefault)
					return true;

				var fieldOrigin = origins.Values.GetValueOrDefault(field.Value);
				if (fieldOrigin is null)
					return false;

				if (fieldOrigin.MayBeExpired)
					return false;

				return fieldOrigin.Roots.All(root => isolatedBackings?.Contains(root) == true);

			case MirLambda lambda:
				if (MirCallEffects.HasDetachedSnapshotCaptures(body, lambda))
					return true;

				if (isolatedBackings is null)
					return false;

				return MirCallEffects.PrivateCaptureRoots(body, lambda, origins, isolatedBackings) is not null;

			case MirBoundMethodDelegate method:
				return MirCallEffects.HasExactBackingReceiver(body, method, origins);

			case MirRawAddress or MirRawCast or MirRawDereference or MirRawIndex or MirInlineAsm:
				return false;

			default:
				return true;
		}

		// <summary>
		// Checks that a local is non-heap storage whose type supports owner
		// transport.
		// </summary>
		bool IsIndependentOwner(HirLocalId local)
		{
			var storage = body.Locals[local.Ordinal];

			return !storage.IsHeapAllocated
				&& HirDeferOwnerCapture.SupportsTransport(storage.Type, body.StorageShapes);
		}

		// <summary>
		// Checks whether an evaluated value carries a reference origin.
		// </summary>
		bool CarriesOrigin(MirValueId value)
		{
			var operand = (MirValueInstruction)body.Blocks[value.Block.Ordinal].Instructions[value.Ordinal];

			return MirReferenceOrigins.CarriesOrigin(body, operand.Type);
		}

		// <summary>
		// Checks that a stored reference reaches only non-heap or isolated
		// backing and never a captured slot.
		// </summary>
		bool IsConfinedStore(MirPlaceId destination, MirValueId value)
		{
			if (!CarriesOrigin(value))
				return true;

			var targets = origins.Resolve(body, destination)
				?? origins.PossibleTargets(body, destination, ImmutableHashSet<HirLocalId>.Empty);
			if (targets is not { IsEmpty: false })
				return false;

			return targets.All(IsConfinedTarget);
		}

		// <summary>
		// Checks that one resolved store target is isolated and uncaptured.
		// </summary>
		bool IsConfinedTarget(HirLocalId target)
		{
			if (body.Locals[target.Ordinal].IsHeapAllocated && isolatedBackings?.Contains(target) != true)
				return false;

			return !body.CaptureSlots.Any(capture => capture.Local == target);
		}

		// <summary>
		// Checks that every capture is scalar or has a matching destination
		// snapshot and every snapshot is independently transportable.
		// </summary>
		bool IsValidDeferRegistration(MirDeferRegister registration)
		{
			if (!registration.Captures.All(capture => IsValidDeferCapture(registration, capture)))
				return false;

			return registration.Snapshots.All(IsValidDeferSnapshot);
		}

		// <summary>
		// Checks that one capture is scalar or an independent owner with a
		// destination-bearing snapshot.
		// </summary>
		bool IsValidDeferCapture(MirDeferRegister registration, HirLocalId capture)
		{
			if (ScalarPrimitiveFacts.IsScalar(body.Locals[capture.Ordinal].Type))
				return true;

			if (!IsIndependentOwner(capture))
				return false;

			return registration.Snapshots.Any(snapshot => snapshot.Local == capture && snapshot.Destination.HasValue);
		}

		// <summary>
		// Checks that one registration snapshot is either a scalar copy or an
		// independently owned destination transfer.
		// </summary>
		bool IsValidDeferSnapshot(MirDeferSnapshot snapshot)
		{
			if (snapshot.Destination is not { } destination)
				return ScalarPrimitiveFacts.IsScalar(body.Locals[snapshot.Local.Ordinal].Type);

			if (!IsIndependentOwner(snapshot.Local))
				return false;

			if (!IsIndependentOwner(destination))
				return false;

			return !CarriesOrigin(snapshot.Value);
		}

		// <summary>
		// Checks that a staged move is non-runtime-selected, resolves to a
		// static source and transports an independent owner.
		// </summary>
		bool IsValidStageMove(MirStageMove move)
		{
			if (move.RuntimeSelected)
				return false;

			if (MirDirectPlace.Resolve(body, move.Source) is not { HasDynamicIndex: false } source)
				return false;

			if (!IsIndependentOwner(source.Local))
				return false;

			return HirDeferOwnerCapture.SupportsTransport(move.Type, body.StorageShapes);
		}
	}

	/// <summary>
	/// An exact backing-transfer body cannot rely on an opaque call
	/// to keep its active allocations private. An isolated scalar call
	/// before acquisition, or a verified local call receiving only
	/// scalar snapshots and disjoint scalar stack loans, cannot reach
	/// a heap backing. Selected callbacks and iterators can use the same
	/// isolation proof if it covers every relevant backing.
	/// The actual allocation selection remains a return-edge obligation.
	/// </summary>
	private static bool VerifyBackingTransferCall(MirBody body, MirInstruction instruction, MirReferenceOrigins origins, MirCallEffects? effects, bool noActiveBacking,
		ImmutableHashSet<HirLocalId>? isolatedBackings)
	{
		if (instruction is not (MirInvoke or MirNativeInvoke or MirDelegateInvoke or MirOptionalInvoke
			or MirIteratorInvoke or MirIntrinsic or MirConstruct or MirConstructInto or MirBeginConstructorReplacement))
		{
			return true;
		}

		if (instruction is MirConstruct construct)
		{
			var destination = body.Blocks[construct.Destination.Block.Ordinal].Instructions[construct.Destination.Ordinal];
			if (destination is MirHeapReserve { Kind: HirHeapKind.Object })
				return true;
		}

		if (effects is null)
			return false;

		if (instruction is MirDelegateInvoke callback)
			return IsPreservingCall(effects, callback);

		if (instruction is MirIteratorInvoke iteration)
			return IsPreservingIterator(effects, iteration);

		if (instruction is not MirInvoke call)
			return false;

		// The existing SDK proof checks the complete wrapper, selected
		// runtime binding and scalar-only argument. It does not grant
		// purity or authorize an arbitrary transitive native dependency.
		if (effects.ProvesScalarConsoleCall(body, call))
			return true;

		// A verified local reference-returning definition may retain
		// dependencies only in its actual result. Keep this proof distinct
		// from the scalar non-retention contract and still validate every
		// evaluated input and the exact return-edge backing selection.
		if (!effects.ProvesBackingPreservingCall(body, call))
		{
			var returnOrigin = effects.ReturnOrigin(body, call, origins);
			if (returnOrigin is not { HasCompleteBackingOrigins: true, MayBeExpired: false })
			{
				if (noActiveBacking && effects.IsIsolatedScalarInvocation(body, call, origins))
					return true;

				return effects.IsDisjointScalarInvocation(body, call, origins);
			}
		}

		// A receiver is a place, not the first declared argument. The
		// closed callee proof still requires a known local root or complete
		// evidence that the receiver does not carry a local backing.
		if (call.Receiver is { } receiver)
		{
			if (origins.Resolve(body, receiver) is not { Count: 1 })
			{
				if (!origins.HasExternalBacking(body, receiver))
					return false;
			}
		}

		for (var index = 0; index < call.Arguments.Length; index++)
		{
			var parameter = call.Selection.Signature.Parameters[index];
			if (parameter.PassingMode == HirPassingMode.Value)
				continue;

			if (!origins.Values.TryGetValue(call.Arguments[index], out var origin))
				return false;

			if (!origin.HasCompleteBackingOrigins)
				return false;

			if (origin.MayBeExpired)
				return false;

			if (!origin.RequiredRoots.SetEquals(origin.Roots))
				return false;

			if (!origin.Roots.IsEmpty)
			{
				if (!origin.IsComplete)
					return false;

				if (origin.Roots.Count != 1)
					return false;
			}
		}

		return true;

		// <summary>
		// Checks that a delegate invoke is backing-preserving or an admitted
		// private backing boundary.
		// </summary>
		bool IsPreservingCall(MirCallEffects activeEffects, MirDelegateInvoke callback)
		{
			if (activeEffects.ProvesBackingPreservingCall(body, callback, origins))
				return true;

			if (isolatedBackings is null)
				return false;

			return activeEffects.IsPrivateBackingBoundary(body, callback, origins, isolatedBackings);
		}

		// <summary>
		// Checks that an iterator invoke is backing-preserving or an admitted
		// private backing boundary.
		// </summary>
		bool IsPreservingIterator(MirCallEffects activeEffects, MirIteratorInvoke iteration)
		{
			if (activeEffects.ProvesBackingPreservingIterator(body, iteration, origins))
				return true;

			if (isolatedBackings is null)
				return false;

			return activeEffects.IsPrivateBackingBoundary(body, iteration, origins, isolatedBackings);
		}
	}

}
