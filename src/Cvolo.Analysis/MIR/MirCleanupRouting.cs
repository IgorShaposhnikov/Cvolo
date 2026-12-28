using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Validates the explicit invocation/continuation protocol for shared
/// cleanup bodies. A staged value belongs to its actual route, not all
/// predecessors of the shared action. Owner-state and complete discharge
/// proofs are separate flow-analysis obligations.
/// </summary>
internal sealed class MirCleanupRouting
{
	private readonly Dictionary<MirBlockId, (MirBlockId Invocation, TypeIdentity Type, HirOrigin Origin)> _continuationValues;
	private readonly Dictionary<HirRegionId, MirDeferRegister> _registrations;
	private readonly Dictionary<HirRegionId, (MirBlockId Block, int Ordinal)> _detachedActivations;

	/// <summary>
	/// Stores the validated continuation values, registrations and detached
	/// activation positions for one cleanup routing graph.
	/// </summary>
	private MirCleanupRouting(Dictionary<MirBlockId, (MirBlockId Invocation, TypeIdentity Type, HirOrigin Origin)> continuationValues,
		Dictionary<HirRegionId, MirDeferRegister> registrations, Dictionary<HirRegionId, (MirBlockId Block, int Ordinal)> detachedActivations)
	{
		_continuationValues = continuationValues;
		_registrations = registrations;
		_detachedActivations = detachedActivations;
	}

	/// <summary>
	/// For a detached action, outer storage must already exist at its
	/// actual registration or finally activation. This is a lexical
	/// availability check, not a synthetic executable predecessor.
	/// </summary>
	internal bool TryGetDetachedActivation(ImmutableArray<HirRegionId> scopePath, HirRegionId declaration,
		out (MirBlockId Block, int Ordinal) activation)
	{
		var declarationIndex = scopePath.IndexOf(declaration);

		for (var index = 0; index < declarationIndex; index++)
		{
			if (_detachedActivations.TryGetValue(scopePath[index], out activation))
				return true;
		}

		activation = default;

		return false;
	}

	/// <summary>
	/// Checks whether one cleanup value matches the exact invocation, type
	/// and origin recorded for its continuation block.
	/// </summary>
	internal bool IsContinuationValue(MirBlockId block, int ordinal, MirCleanupValue value)
	{
		if (ordinal != 0)
		{
			return false;
		}

		if (!_continuationValues.TryGetValue(block, out var expected))
		{
			return false;
		}

		if (value.Invocation != expected.Invocation)
		{
			return false;
		}

		if (!value.Type.Equals(expected.Type))
		{
			return false;
		}

		return value.Origin == expected.Origin;
	}

	/// <summary>
	/// Checks whether an outer registration still allows a local to be
	/// referenced at the declaration site.
	/// </summary>
	internal bool AllowsLocal(ImmutableArray<HirRegionId> scopePath, HirRegionId declaration, HirLocalId local)
	{
		var declarationIndex = scopePath.IndexOf(declaration);

		for (var index = 0; index < declarationIndex; index++)
		{
			if (!_registrations.TryGetValue(scopePath[index], out var registration))
			{
				continue;
			}

			if (!registration.Captures.Contains(local))
			{
				return false;
			}

			if (registration.Snapshots.Any(snapshot => snapshot.Local == local))
			{
				return false;
			}
		}

		return true;
	}

	/// <summary>
	/// A capture address is available only inside the action that owns its
	/// registration. A sibling action or ordinary continuation cannot use it.
	/// </summary>
	internal bool AllowsSnapshot(ImmutableArray<HirRegionId> scopePath, HirRegionId action, HirLocalId local)
	{
		foreach (var scope in scopePath)
		{
			if (_registrations.TryGetValue(scope, out var registration))
			{
				if (scope != action)
				{
					return false;
				}

				return registration.Snapshots.Any(snapshot => snapshot.Local == local && snapshot.Destination is null);
			}
		}

		return false;
	}

	/// <summary>
	/// Only the corresponding action entry may extract an owning snapshot,
	/// once, in the same order as registration. The prefix is checked
	/// separately to ensure immediate initialization of the destination.
	/// </summary>
	internal bool AllowsOwnerTake(MirBlockId block, int ordinal, MirTakeDeferOwner take, MirBody body)
	{
		if (!_registrations.TryGetValue(take.Action, out var registration))
		{
			return false;
		}

		var actionEntry = body.CleanupActions.Single(action => action.Scope == take.Action).Entry;
		if (actionEntry != block)
		{
			return false;
		}

		var owners = registration.Snapshots
			.Where(snapshot => snapshot.Destination.HasValue)
			.ToArray();

		if (ordinal % 3 != 1)
		{
			return false;
		}

		var ownerIndex = ordinal / 3;
		if (ownerIndex >= owners.Length)
		{
			return false;
		}

		return owners[ownerIndex].Local == take.Source;
	}

	/// <summary>
	/// Validates the shared cleanup invocation and continuation protocol for
	/// all actions in the body and returns the routing facts on success.
	/// </summary>
	internal static MirCleanupRouting? Create(MirBody body, MirControlFlow flow, IReadOnlyDictionary<HirRegionId, MirScope> scopes)
	{
		if (body.CleanupActions.IsDefault)
			return null;

		var actions = new Dictionary<HirRegionId, MirCleanupAction>();

		foreach (var action in body.CleanupActions)
		{
			if (action is null)
			{
				return null;
			}

			if (!scopes.TryGetValue(action.Scope, out var scope))
			{
				return null;
			}

			if (scope.Parent is null)
			{
				return null;
			}

			if (!IsBlock(action.Entry))
			{
				return null;
			}

			if (body.Blocks[action.Entry.Ordinal].Scope != action.Scope)
			{
				return null;
			}

			if (action.Origin.FilePath != scope.Origin.FilePath)
			{
				return null;
			}

			if (action.Registration is { } registration)
			{
				if (!ReferenceEquals(registration.Revision, body.SourceRevision))
				{
					return null;
				}

				if (registration.Ordinal < 0)
				{
					return null;
				}
			}

			var addedAction = actions.TryAdd(action.Scope, action);
			if (!addedAction)
			{
				return null;
			}
		}

		var groups = actions.Values.ToLookup(action => scopes[action.Scope].Parent!.Value);

		foreach (var group in groups)
		{
			var counted = group.Count(action => action.IsCounted);
			var stacked = group.Count(action => action.IsStacked);

			if (counted != 0)
			{
				if (group.Count() != 1)
				{
					return null;
				}

				if (stacked != 0)
				{
					return null;
				}
			}

			if (stacked != 0)
			{
				if (stacked != group.Count())
				{
					return null;
				}
			}

			if (group.Any(IsUnregisteredCountedOrStackedAction))
			{
				return null;
			}
		}

		var registrations = new Dictionary<HirRegionId, (MirBlockId Block, MirDeferRegister Register)>();
		var finallyActivations = new Dictionary<HirRegionId, MirBlockId>();
		var invocations = new Dictionary<MirBlockId, MirEnterCleanup>();
		var resumes = new Dictionary<HirRegionId, (MirBlockId Block, MirResumeCleanup Resume)>();

		foreach (var block in body.Blocks)
		{
			foreach (var activate in block.Instructions.OfType<MirFinallyActivate>())
			{
				if (!actions.TryGetValue(activate.Action, out var action))
				{
					return null;
				}

				if (action.Registration is not null)
				{
					return null;
				}

				if (scopes[activate.Action].Parent != block.Scope)
				{
					return null;
				}

				if (activate.Origin != scopes[block.Scope].Origin)
				{
					return null;
				}

				var addedActivation = finallyActivations.TryAdd(activate.Action, block.Id);
				if (!addedActivation)
				{
					return null;
				}

				if (block.Instructions.Length != 1)
				{
					return null;
				}

				if (block.Terminator is not MirGoto)
				{
					return null;
				}

				// The activation belongs to entry into this try control scope,
				// not a loop backedge or another block already inside it.
				var predecessors = flow.Predecessors(block.Id);
				if (predecessors.Count != 1)
				{
					return null;
				}

				var hasEnteringPredecessor = MirControlFlow.Successors(body.Blocks[predecessors[0].Ordinal].Terminator)
					.Any(edge => edge.Target == block.Id && edge.EnteredScopes.Contains(block.Scope));
				if (!hasEnteringPredecessor)
				{
					return null;
				}
			}

			foreach (var register in block.Instructions.OfType<MirDeferRegister>())
			{
				if (!actions.TryGetValue(register.Action, out var action))
				{
					return null;
				}

				if (action.Registration != register.Registration)
				{
					return null;
				}

				if (action.Origin != register.Origin)
				{
					return null;
				}

				if (scopes[register.Action].Parent is not { } owner)
				{
					return null;
				}

				if (!MirScopeTransitions.ExitPath(scopes, block.Scope).Contains(owner))
				{
					return null;
				}

				if (register.Captures.IsDefault)
				{
					return null;
				}

				var distinctCaptureCount = register.Captures
					.Distinct()
					.Count();
				if (distinctCaptureCount != register.Captures.Length)
				{
					return null;
				}

				if (register.Snapshots.IsDefault)
				{
					return null;
				}

				if (register.Snapshots.Any(snapshot => snapshot is null))
				{
					return null;
				}

				if (!action.IsStacked)
				{
					if (register.Snapshots.Any(snapshot => snapshot.Destination.HasValue))
					{
						return null;
					}
				}

				if (action.IsCounted)
				{
					if (owner == block.Scope)
					{
						return null;
					}

					if (!register.Captures.IsEmpty)
					{
						return null;
					}
				}

				if (action.IsStacked)
				{
					if (register.Snapshots.Length != register.Captures.Length)
					{
						return null;
					}

					if (groups[owner].Count() == 1 && register.Captures.IsEmpty)
					{
						return null;
					}
				}

				if (owner != block.Scope)
				{
					if (!action.IsStacked)
					{
						if (!register.Captures.IsEmpty)
						{
							return null;
						}
					}
				}

				var addedRegistration = registrations.TryAdd(register.Action, (block.Id, register));
				if (!addedRegistration)
				{
					return null;
				}
			}

			switch (block.Terminator)
			{
				case MirDeferPending pending:
					if (!actions.TryGetValue(pending.Action, out var counted))
					{
						return null;
					}

					if (!counted.IsCounted)
					{
						return null;
					}

					if (scopes[counted.Scope].Parent != block.Scope)
					{
						return null;
					}

					if (!IsBlock(pending.Pending.Target))
					{
						return null;
					}

					if (!IsBlock(pending.Empty.Target))
					{
						return null;
					}

					if (body.Blocks[pending.Pending.Target.Ordinal].Terminator is not MirEnterCleanup countedEnter)
					{
						return null;
					}

					if (countedEnter.Action != counted.Scope)
					{
						return null;
					}

					var guardPredecessors = flow.Predecessors(pending.Pending.Target);
					if (guardPredecessors.Count != 1)
					{
						return null;
					}

					if (guardPredecessors[0] != block.Id)
					{
						return null;
					}

					break;

				case MirDeferDispatch dispatch:
					if (dispatch.Owner != block.Scope)
					{
						return null;
					}

					if (dispatch.Arms.IsDefaultOrEmpty)
					{
						return null;
					}

					if (!IsBlock(dispatch.Empty.Target))
					{
						return null;
					}

					if (dispatch.Arms.Any(arm => arm is null))
					{
						return null;
					}

					if (dispatch.Arms.Length != groups[dispatch.Owner].Count())
					{
						return null;
					}

					var armScopes = dispatch.Arms
						.Select(arm => arm.Action)
						.ToHashSet();
					var hasMatchingArmScopes = armScopes.SetEquals(groups[dispatch.Owner]
						.Select(action => action.Scope));
					if (!hasMatchingArmScopes)
					{
						return null;
					}

					foreach (var arm in dispatch.Arms)
					{
						if (!actions.TryGetValue(arm.Action, out var stacked))
						{
							return null;
						}

						if (!stacked.IsStacked)
						{
							return null;
						}

						if (!IsBlock(arm.Edge.Target))
						{
							return null;
						}

						if (body.Blocks[arm.Edge.Target.Ordinal].Terminator is not MirEnterCleanup stackedEnter)
						{
							return null;
						}

						if (stackedEnter.Action != arm.Action)
						{
							return null;
						}

						var armPredecessors = flow.Predecessors(arm.Edge.Target);
						if (armPredecessors.Count != 1)
						{
							return null;
						}

						if (armPredecessors[0] != block.Id)
						{
							return null;
						}
					}

					break;

				case MirEnterCleanup enter:
					if (!actions.TryGetValue(enter.Action, out var entered))
					{
						return null;
					}

					if (enter.Entry.Target != entered.Entry)
					{
						return null;
					}

					if (enter.Entry.Arguments.IsDefault)
					{
						return null;
					}

					if (!enter.Entry.Arguments.IsEmpty)
					{
						return null;
					}

					if (enter.Entry.EnteredScopes.IsDefault)
					{
						return null;
					}

					if (!enter.Entry.EnteredScopes.Contains(enter.Action))
					{
						return null;
					}

					invocations.Add(block.Id, enter);

					break;

				case MirResumeCleanup resume:
					if (!actions.ContainsKey(resume.Action))
					{
						return null;
					}

					if (resume.Action != block.Scope)
					{
						return null;
					}

					if (resume.Routes.IsDefault)
					{
						return null;
					}

					var addedResume = resumes.TryAdd(resume.Action, (block.Id, resume));
					if (!addedResume)
					{
						return null;
					}

					break;

				case MirReturn:
					if (MirScopeTransitions.ExitPath(scopes, block.Scope).Any(actions.ContainsKey))
					{
						return null;
					}

					break;
			}

			foreach (var edge in MirControlFlow.Successors(block.Terminator))
			{
				if (edge.EnteredScopes.IsDefault || edge.ExitedScopes.IsDefault)
				{
					return null;
				}

				foreach (var enteredScope in edge.EnteredScopes)
				{
					if (!actions.ContainsKey(enteredScope))
					{
						continue;
					}

					if (block.Terminator is not MirEnterCleanup entry)
					{
						return null;
					}

					if (entry.Action != enteredScope)
					{
						return null;
					}
				}

				foreach (var exitedScope in edge.ExitedScopes)
				{
					if (!actions.ContainsKey(exitedScope))
					{
						continue;
					}

					if (block.Terminator is not MirResumeCleanup exit)
					{
						return null;
					}

					if (exit.Action != exitedScope)
					{
						return null;
					}
				}
			}
		}

		var registeredActionCount = actions.Values.Count(action => action.Registration.HasValue);
		if (registrations.Count != registeredActionCount)
		{
			return null;
		}

		var activationActionCount = actions.Values.Count(action => action.Registration is null);
		if (finallyActivations.Count != activationActionCount)
		{
			return null;
		}

		foreach (var (id, (_, registration)) in registrations)
		{
			var owners = registration.Snapshots
				.Where(snapshot => snapshot.Destination.HasValue)
				.ToArray();
			var entry = body.Blocks[actions[id].Entry.Ordinal];
			if (owners.Length > entry.Instructions.Length / 3)
			{
				return null;
			}

			var distinctDestinations = owners
				.Select(snapshot => snapshot.Destination)
				.Distinct()
				.Count();
			if (distinctDestinations != owners.Length)
			{
				return null;
			}

			for (var index = 0; index < owners.Length; index++)
			{
				var snapshot = owners[index];
				var ordinal = index * 3;
				if (entry.Instructions[ordinal] is not MirStorageBegin begin)
				{
					return null;
				}

				if (begin.Local != snapshot.Destination)
				{
					return null;
				}

				if (entry.Instructions[ordinal + 1] is not MirTakeDeferOwner take)
				{
					return null;
				}

				if (take.Action != id)
				{
					return null;
				}

				if (take.Source != snapshot.Local)
				{
					return null;
				}

				if (take.FieldStateCount != snapshot.FieldStateCount)
				{
					return null;
				}

				if (entry.Instructions[ordinal + 2] is not MirInitialize initialize)
				{
					return null;
				}

				if (initialize.Local != begin.Local)
				{
					return null;
				}

				if (initialize.Value != new MirValueId(entry.Id, ordinal + 1))
				{
					return null;
				}
			}
		}

		var controlEntries = new Dictionary<HirRegionId, MirBlockId>();

		foreach (var (action, activation) in finallyActivations)
		{
			var addedControlEntry = controlEntries.TryAdd(scopes[action].Parent!.Value, activation);
			if (!addedControlEntry)
			{
				return null;
			}
		}

		foreach (var block in body.Blocks)
		{
			foreach (var edge in MirControlFlow.Successors(block.Terminator))
			{
				foreach (var enteredScope in edge.EnteredScopes)
				{
					if (!controlEntries.TryGetValue(enteredScope, out var entry))
					{
						continue;
					}

					if (edge.Target != entry)
					{
						return null;
					}
				}
			}
		}

		var routed = new HashSet<MirBlockId>();
		var continuationValues = new Dictionary<MirBlockId, (MirBlockId Invocation, TypeIdentity Type, HirOrigin Origin)>();
		var continuations = new HashSet<MirBlockId>();

		foreach (var action in actions.Values)
		{
			var entries = invocations
				.Where(pair => pair.Value.Action == action.Scope)
				.ToArray();
			if (entries.Length == 0)
			{
				if (flow.IsReachable(action.Entry))
				{
					return null;
				}

				var entryPredecessors = flow.Predecessors(action.Entry);
				if (entryPredecessors.Count != 0)
				{
					return null;
				}

				if (resumes.TryGetValue(action.Scope, out var dormant))
				{
					if (!dormant.Resume.Routes.IsEmpty)
					{
						return null;
					}
				}

				continue;
			}

			// Every edge leaving an action scope was checked above. Without
			// a resume, an invocation can only remain in the action or abort;
			// neither outcome may manufacture a continuation.
			if (!resumes.TryGetValue(action.Scope, out var completion))
			{
				foreach (var (invocation, enter) in entries)
				{
					var addedInvocation = routed.Add(invocation);
					if (!addedInvocation)
					{
						return null;
					}

					if (!action.IsCounted && !action.IsStacked)
					{
						if (registrations.TryGetValue(action.Scope, out var registration))
						{
							if (!flow.Dominates(registration.Block, invocation))
							{
								return null;
							}
						}
					}

					if (finallyActivations.TryGetValue(action.Scope, out var activation))
					{
						if (!flow.Dominates(activation, invocation))
						{
							return null;
						}
					}

					if (!action.IsCounted && !action.IsStacked)
						continue;

					if (flow.Predecessors(invocation) is not { Count: 1 } incoming)
						return null;

					var check = body.Blocks[incoming[0].Ordinal];
					var empty = check.Terminator switch
					{
						MirDeferPending pending when IsPendingEmptyForInvocation(pending, action, invocation) => pending.Empty,
						MirDeferDispatch dispatch when HasDispatchArmForInvocation(dispatch, action, invocation) => dispatch.Empty,
						_ => null
					};
					if (empty is null)
						return null;

					if (enter.Staged is { } staged)
					{
						if (staged != new MirValueId(check.Id, 0))
						{
							return null;
						}

						if (check.Instructions.Length != 1)
						{
							return null;
						}

						if (check.Instructions[0] is not MirBlockParameter)
						{
							return null;
						}

						if (!empty.Arguments.SequenceEqual(new[] { staged }))
						{
							return null;
						}
					}
					else if (!check.Instructions.IsEmpty || !empty.Arguments.IsEmpty)
					{
						return null;
					}
				}

				continue;
			}

			var (resumeBlock, resume) = completion;
			if (resume.Routes.IsEmpty)
				return null;

			foreach (var route in resume.Routes)
			{
				var target = route.Continuation.Target;

				if (!invocations.TryGetValue(route.Invocation, out var enter))
				{
					return null;
				}

				if (enter.Action != action.Scope)
				{
					return null;
				}

				var addedInvocation = routed.Add(route.Invocation);
				if (!addedInvocation)
				{
					return null;
				}

				var addedContinuation = continuations.Add(target);
				if (!addedContinuation)
				{
					return null;
				}

				if (!IsBlock(target))
				{
					return null;
				}

				if (body.Blocks[target.Ordinal].Scope != scopes[action.Scope].Parent)
				{
					return null;
				}

				if (route.Continuation.Arguments.IsDefault)
				{
					return null;
				}

				if (!route.Continuation.Arguments.IsEmpty)
				{
					return null;
				}

				if (route.Continuation.ExitedScopes.IsDefault)
				{
					return null;
				}

				if (!route.Continuation.ExitedScopes.Contains(action.Scope))
				{
					return null;
				}

				var predecessors = flow.Predecessors(target);
				if (predecessors.Count != 1)
				{
					return null;
				}

				if (predecessors[0] != resumeBlock)
				{
					return null;
				}

				if (!action.IsCounted && !action.IsStacked)
				{
					if (registrations.TryGetValue(action.Scope, out var registration))
					{
						if (!flow.Dominates(registration.Block, route.Invocation))
						{
							return null;
						}
					}
				}

				if (finallyActivations.TryGetValue(action.Scope, out var activation))
				{
					if (!flow.Dominates(activation, route.Invocation))
					{
						return null;
					}
				}

				if (action.IsCounted || action.IsStacked)
				{
					var incomingPredecessors = flow.Predecessors(route.Invocation);
					if (incomingPredecessors.Count != 1)
					{
						return null;
					}

					if (body.Blocks[target.Ordinal].Terminator is not MirGoto repeat)
					{
						return null;
					}

					if (repeat.Edge.Target != incomingPredecessors[0])
					{
						return null;
					}

					var check = body.Blocks[incomingPredecessors[0].Ordinal];
					var empty = check.Terminator switch
					{
						MirDeferPending pending when IsPendingEmptyForInvocation(pending, action, route.Invocation) => pending.Empty,
						MirDeferDispatch dispatch when HasDispatchArmForInvocation(dispatch, action, route.Invocation) => dispatch.Empty,
						_ => null
					};

					if (empty is null)
					{
						return null;
					}

					var continuation = body.Blocks[target.Ordinal];

					if (enter.Staged is { } stagedValue)
					{
						if (stagedValue != new MirValueId(check.Id, 0))
						{
							return null;
						}

						if (check.Instructions.Length != 1)
						{
							return null;
						}

						if (check.Instructions[0] is not MirBlockParameter)
						{
							return null;
						}

						if (continuation.Instructions.Length != 1)
						{
							return null;
						}

						if (!repeat.Edge.Arguments.SequenceEqual(new[] { new MirValueId(target, 0) }))
						{
							return null;
						}

						if (!empty.Arguments.SequenceEqual(new[] { stagedValue }))
						{
							return null;
						}
					}
					else
					{
						if (!check.Instructions.IsEmpty)
						{
							return null;
						}

						if (!continuation.Instructions.IsEmpty)
						{
							return null;
						}

						if (!repeat.Edge.Arguments.IsEmpty)
						{
							return null;
						}

						if (!empty.Arguments.IsEmpty)
						{
							return null;
						}
					}
				}

				var first = body.Blocks[target.Ordinal].Instructions.FirstOrDefault();

				if (enter.Staged is { } staged)
				{
					if (!IsBlock(staged.Block))
					{
						return null;
					}

					if (staged.Ordinal < 0 || staged.Ordinal >= body.Blocks[staged.Block.Ordinal].Instructions.Length)
					{
						return null;
					}

					var stagedInstruction = body.Blocks[staged.Block.Ordinal].Instructions[staged.Ordinal];
					if (stagedInstruction is not MirValueInstruction value)
					{
						return null;
					}

					if (!MirTypeContracts.SupportsValue(value.Type, body.StorageShapes))
					{
						return null;
					}

					if (first is not MirCleanupValue resumed)
					{
						return null;
					}

					if (resumed.Invocation != route.Invocation)
					{
						return null;
					}

					if (!resumed.Type.Equals(value.Type))
					{
						return null;
					}

					if (resumed.Origin != enter.Origin)
					{
						return null;
					}

					continuationValues.Add(target, (route.Invocation, value.Type, enter.Origin));
				}
				else if (first is MirCleanupValue or MirBlockParameter)
				{
					return null;
				}
			}
		}

		if (routed.Count != invocations.Count)
			return null;

		var detachedActivations = new Dictionary<HirRegionId, (MirBlockId Block, int Ordinal)>();

		foreach (var action in actions.Values)
		{
			if (flow.IsReachable(action.Entry) || flow.Predecessors(action.Entry).Count != 0)
			{
				continue;
			}

			if (registrations.TryGetValue(action.Scope, out var registration))
			{
				var ordinal = body.Blocks[registration.Block.Ordinal].Instructions.IndexOf(registration.Register);
				detachedActivations.Add(action.Scope, (registration.Block, ordinal));
			}
			else if (finallyActivations.TryGetValue(action.Scope, out var activation))
			{
				detachedActivations.Add(action.Scope, (activation, 0));
			}
		}

		return new MirCleanupRouting(
			continuationValues,
			registrations.ToDictionary(pair => pair.Key, pair => pair.Value.Register),
			detachedActivations);

		// <summary>
		// Checks whether a block id belongs to this graph revision and lies
		// within the body block array.
		// </summary>
		bool IsBlock(MirBlockId id)
		{
			if (!ReferenceEquals(id.Revision, body.Revision))
			{
				return false;
			}

			return id.Ordinal >= 0 && id.Ordinal < body.Blocks.Length;
		}
	}

	/// <summary>
	/// Checks whether a cleanup action is counted or stacked but lacks the
	/// registration required for that mode.
	/// </summary>
	private static bool IsUnregisteredCountedOrStackedAction(MirCleanupAction action)
	{
		if (!action.IsCounted && !action.IsStacked)
		{
			return false;
		}

		return action.Registration is null;
	}

	/// <summary>
	/// Checks whether a pending-defer terminator guards the recorded
	/// invocation of a counted cleanup action.
	/// </summary>
	private static bool IsPendingEmptyForInvocation(MirDeferPending pending, MirCleanupAction action, MirBlockId invocation)
	{
		if (!action.IsCounted)
		{
			return false;
		}

		if (pending.Action != action.Scope)
		{
			return false;
		}

		return pending.Pending.Target == invocation;
	}

	/// <summary>
	/// Checks whether a dispatch terminator has an arm for the recorded
	/// invocation of a stacked cleanup action.
	/// </summary>
	private static bool HasDispatchArmForInvocation(MirDeferDispatch dispatch, MirCleanupAction action, MirBlockId invocation)
	{
		if (!action.IsStacked)
		{
			return false;
		}

		return dispatch.Arms.Any(arm => arm.Action == action.Scope && arm.Edge.Target == invocation);
	}
}
