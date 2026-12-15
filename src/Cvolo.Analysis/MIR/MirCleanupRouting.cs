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

	internal bool IsContinuationValue(MirBlockId block, int ordinal, MirCleanupValue value)
	{
		return ordinal == 0 && _continuationValues.TryGetValue(block, out var expected)
			&& value.Invocation == expected.Invocation && value.Type.Equals(expected.Type) && value.Origin == expected.Origin;
	}

	internal bool AllowsLocal(ImmutableArray<HirRegionId> scopePath, HirRegionId declaration, HirLocalId local)
	{
		var declarationIndex = scopePath.IndexOf(declaration);
		for (var index = 0; index < declarationIndex; index++)
		{
			if (_registrations.TryGetValue(scopePath[index], out var registration)
				&& (!registration.Captures.Contains(local) || registration.Snapshots.Any(snapshot => snapshot.Local == local)))
				return false;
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
				return scope == action && registration.Snapshots.Any(snapshot => snapshot.Local == local && snapshot.Destination is null);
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
		if (!_registrations.TryGetValue(take.Action, out var registration)
			|| body.CleanupActions.Single(action => action.Scope == take.Action).Entry != block)
			return false;

		var owners = registration.Snapshots.Where(snapshot => snapshot.Destination.HasValue).ToArray();
		return ordinal % 3 == 1 && ordinal / 3 < owners.Length && owners[ordinal / 3].Local == take.Source;
	}

	internal static MirCleanupRouting? Create(MirBody body, MirControlFlow flow, IReadOnlyDictionary<HirRegionId, MirScope> scopes)
	{
		if (body.CleanupActions.IsDefault)
			return null;

		var actions = new Dictionary<HirRegionId, MirCleanupAction>();
		foreach (var action in body.CleanupActions)
		{
			if (action is null || !scopes.TryGetValue(action.Scope, out var scope) || scope.Parent is null
				|| !IsBlock(action.Entry) || body.Blocks[action.Entry.Ordinal].Scope != action.Scope
				|| action.Origin.FilePath != scope.Origin.FilePath
				|| action.Registration is { } registration && (!ReferenceEquals(registration.Revision, body.SourceRevision) || registration.Ordinal < 0)
				|| !actions.TryAdd(action.Scope, action))
				return null;
		}

		var groups = actions.Values.ToLookup(action => scopes[action.Scope].Parent!.Value);
		foreach (var group in groups)
		{
			var counted = group.Count(action => action.IsCounted);
			var stacked = group.Count(action => action.IsStacked);
			if (counted != 0 && (group.Count() != 1 || stacked != 0)
				|| stacked != 0 && stacked != group.Count()
				|| group.Any(action => (action.IsCounted || action.IsStacked) && action.Registration is null))
				return null;
		}

		var registrations = new Dictionary<HirRegionId, (MirBlockId Block, MirDeferRegister Register)>();
		var finallyActivations = new Dictionary<HirRegionId, MirBlockId>();
		var invocations = new Dictionary<MirBlockId, MirEnterCleanup>();
		var resumes = new Dictionary<HirRegionId, (MirBlockId Block, MirResumeCleanup Resume)>();
		foreach (var block in body.Blocks)
		{
			foreach (var activate in block.Instructions.OfType<MirFinallyActivate>())
			{
				if (!actions.TryGetValue(activate.Action, out var action) || action.Registration is not null
					|| scopes[activate.Action].Parent != block.Scope || activate.Origin != scopes[block.Scope].Origin
					|| !finallyActivations.TryAdd(activate.Action, block.Id)
					|| block.Instructions.Length != 1 || block.Terminator is not MirGoto)
					return null;

				// The activation belongs to entry into this try control scope,
				// not a loop backedge or another block already inside it.
				var predecessors = flow.Predecessors(block.Id);
				if (predecessors.Count != 1 || !MirControlFlow.Successors(body.Blocks[predecessors[0].Ordinal].Terminator)
					.Any(edge => edge.Target == block.Id && edge.EnteredScopes.Contains(block.Scope)))
					return null;
			}

			foreach (var register in block.Instructions.OfType<MirDeferRegister>())
			{
				if (!actions.TryGetValue(register.Action, out var action) || action.Registration != register.Registration
					|| action.Origin != register.Origin || scopes[register.Action].Parent is not { } owner
					|| !MirScopeTransitions.ExitPath(scopes, block.Scope).Contains(owner)
					|| register.Captures.IsDefault || register.Captures.Distinct().Count() != register.Captures.Length
					|| register.Snapshots.IsDefault || register.Snapshots.Any(snapshot => snapshot is null)
					|| !action.IsStacked && register.Snapshots.Any(snapshot => snapshot.Destination.HasValue)
					|| action.IsCounted && (owner == block.Scope || !register.Captures.IsEmpty)
					|| action.IsStacked && (register.Snapshots.Length != register.Captures.Length
						|| groups[owner].Count() == 1 && register.Captures.IsEmpty)
					|| owner != block.Scope && !action.IsStacked && !register.Captures.IsEmpty
					|| !registrations.TryAdd(register.Action, (block.Id, register)))
					return null;
			}

			switch (block.Terminator)
			{
				case MirDeferPending pending:
					if (!actions.TryGetValue(pending.Action, out var counted) || !counted.IsCounted
						|| scopes[counted.Scope].Parent != block.Scope || !IsBlock(pending.Pending.Target) || !IsBlock(pending.Empty.Target)
						|| body.Blocks[pending.Pending.Target.Ordinal].Terminator is not MirEnterCleanup countedEnter || countedEnter.Action != counted.Scope
						|| flow.Predecessors(pending.Pending.Target) is not { Count: 1 } guardPredecessors || guardPredecessors[0] != block.Id)
						return null;
					break;

				case MirDeferDispatch dispatch:
					if (dispatch.Owner != block.Scope || dispatch.Arms.IsDefaultOrEmpty
						|| !IsBlock(dispatch.Empty.Target) || dispatch.Arms.Any(arm => arm is null)
						|| dispatch.Arms.Length != groups[dispatch.Owner].Count()
						|| !dispatch.Arms.Select(arm => arm.Action).ToHashSet().SetEquals(groups[dispatch.Owner].Select(action => action.Scope)))
						return null;

					foreach (var arm in dispatch.Arms)
					{
						if (!actions.TryGetValue(arm.Action, out var stacked) || !stacked.IsStacked || !IsBlock(arm.Edge.Target)
							|| body.Blocks[arm.Edge.Target.Ordinal].Terminator is not MirEnterCleanup stackedEnter || stackedEnter.Action != arm.Action
							|| flow.Predecessors(arm.Edge.Target) is not { Count: 1 } armPredecessors || armPredecessors[0] != block.Id)
							return null;
					}

					break;

				case MirEnterCleanup enter:
					if (!actions.TryGetValue(enter.Action, out var entered) || enter.Entry.Target != entered.Entry
						|| enter.Entry.Arguments.IsDefault || !enter.Entry.Arguments.IsEmpty
						|| enter.Entry.EnteredScopes.IsDefault || !enter.Entry.EnteredScopes.Contains(enter.Action))
						return null;

					invocations.Add(block.Id, enter);
					break;

				case MirResumeCleanup resume:
					if (!actions.ContainsKey(resume.Action) || resume.Action != block.Scope || resume.Routes.IsDefault
						|| !resumes.TryAdd(resume.Action, (block.Id, resume)))
						return null;

					break;

				case MirReturn:
					if (MirScopeTransitions.ExitPath(scopes, block.Scope).Any(actions.ContainsKey))
						return null;

					break;
			}

			foreach (var edge in MirControlFlow.Successors(block.Terminator))
			{
				if (edge.EnteredScopes.IsDefault || edge.ExitedScopes.IsDefault)
					return null;

				foreach (var scopeId in edge.EnteredScopes)
				{
					if (actions.ContainsKey(scopeId)
						&& (block.Terminator is not MirEnterCleanup entry || entry.Action != scopeId))
						return null;
				}

				foreach (var scopeId in edge.ExitedScopes)
				{
					if (actions.ContainsKey(scopeId)
						&& (block.Terminator is not MirResumeCleanup exit || exit.Action != scopeId))
						return null;
				}
			}
		}

		if (registrations.Count != actions.Values.Count(action => action.Registration.HasValue)
			|| finallyActivations.Count != actions.Values.Count(action => action.Registration is null))
			return null;

		foreach (var (id, (_, registration)) in registrations)
		{
			var owners = registration.Snapshots.Where(snapshot => snapshot.Destination.HasValue).ToArray();
			var entry = body.Blocks[actions[id].Entry.Ordinal];
			if (owners.Length > entry.Instructions.Length / 3
				|| owners.Select(snapshot => snapshot.Destination).Distinct().Count() != owners.Length)
				return null;

			for (var index = 0; index < owners.Length; index++)
			{
				var snapshot = owners[index];
				var ordinal = index * 3;
				if (entry.Instructions[ordinal] is not MirStorageBegin begin || begin.Local != snapshot.Destination
					|| entry.Instructions[ordinal + 1] is not MirTakeDeferOwner take || take.Action != id || take.Source != snapshot.Local
					|| take.FieldStateCount != snapshot.FieldStateCount
					|| entry.Instructions[ordinal + 2] is not MirInitialize initialize || initialize.Local != begin.Local
					|| initialize.Value != new MirValueId(entry.Id, ordinal + 1))
					return null;
			}
		}

		var controlEntries = new Dictionary<HirRegionId, MirBlockId>();
		foreach (var (action, activation) in finallyActivations)
		{
			if (!controlEntries.TryAdd(scopes[action].Parent!.Value, activation))
				return null;
		}

		foreach (var block in body.Blocks)
		{
			foreach (var edge in MirControlFlow.Successors(block.Terminator))
			{
				foreach (var enteredScope in edge.EnteredScopes)
				{
					if (controlEntries.TryGetValue(enteredScope, out var entry) && edge.Target != entry)
						return null;
				}
			}
		}

		var routed = new HashSet<MirBlockId>();
		var continuationValues = new Dictionary<MirBlockId, (MirBlockId Invocation, TypeIdentity Type, HirOrigin Origin)>();
		var continuations = new HashSet<MirBlockId>();
		foreach (var action in actions.Values)
		{
			var entries = invocations.Where(pair => pair.Value.Action == action.Scope).ToArray();
			if (entries.Length == 0)
			{
				if (flow.IsReachable(action.Entry) || flow.Predecessors(action.Entry).Count != 0
					|| resumes.TryGetValue(action.Scope, out var dormant) && !dormant.Resume.Routes.IsEmpty)
					return null;

				continue;
			}

			// Every edge leaving an action scope was checked above. Without
			// a resume, an invocation can only remain in the action or abort;
			// neither outcome may manufacture a continuation.
			if (!resumes.TryGetValue(action.Scope, out var completion))
			{
				foreach (var (invocation, enter) in entries)
				{
					if (!routed.Add(invocation)
						|| !action.IsCounted && !action.IsStacked && registrations.TryGetValue(action.Scope, out var registration) && !flow.Dominates(registration.Block, invocation)
						|| finallyActivations.TryGetValue(action.Scope, out var activation) && !flow.Dominates(activation, invocation))
						return null;

					if (!action.IsCounted && !action.IsStacked)
						continue;

					if (flow.Predecessors(invocation) is not { Count: 1 } incoming)
						return null;

					var check = body.Blocks[incoming[0].Ordinal];
					var empty = check.Terminator switch
					{
						MirDeferPending pending when action.IsCounted && pending.Action == action.Scope && pending.Pending.Target == invocation => pending.Empty,
						MirDeferDispatch dispatch when action.IsStacked && dispatch.Arms.Any(arm => arm.Action == action.Scope && arm.Edge.Target == invocation) => dispatch.Empty,
						_ => null
					};
					if (empty is null)
						return null;

					if (enter.Staged is { } staged)
					{
						if (staged != new MirValueId(check.Id, 0) || check.Instructions.Length != 1
							|| check.Instructions[0] is not MirBlockParameter || !empty.Arguments.SequenceEqual(new[] { staged }))
							return null;
					}
					else if (!check.Instructions.IsEmpty || !empty.Arguments.IsEmpty)
						return null;
				}

				continue;
			}

			var (resumeBlock, resume) = completion;
			if (resume.Routes.IsEmpty)
				return null;

			foreach (var route in resume.Routes)
			{
				var target = route.Continuation.Target;
				if (!invocations.TryGetValue(route.Invocation, out var enter) || enter.Action != action.Scope
					|| !routed.Add(route.Invocation) || !continuations.Add(target) || !IsBlock(target)
					|| body.Blocks[target.Ordinal].Scope != scopes[action.Scope].Parent
					|| route.Continuation.Arguments.IsDefault || !route.Continuation.Arguments.IsEmpty
					|| route.Continuation.ExitedScopes.IsDefault || !route.Continuation.ExitedScopes.Contains(action.Scope)
					|| flow.Predecessors(target) is not { Count: 1 } predecessors || predecessors[0] != resumeBlock)
					return null;

				if (!action.IsCounted && !action.IsStacked && registrations.TryGetValue(action.Scope, out var registration) && !flow.Dominates(registration.Block, route.Invocation)
					|| finallyActivations.TryGetValue(action.Scope, out var activation) && !flow.Dominates(activation, route.Invocation))
					return null;

				if (action.IsCounted || action.IsStacked)
				{
					if (flow.Predecessors(route.Invocation) is not { Count: 1 } incoming
						|| body.Blocks[target.Ordinal].Terminator is not MirGoto repeat || repeat.Edge.Target != incoming[0])
						return null;

					var check = body.Blocks[incoming[0].Ordinal];
					var empty = check.Terminator switch
					{
						MirDeferPending pending when action.IsCounted && pending.Action == action.Scope && pending.Pending.Target == route.Invocation => pending.Empty,
						MirDeferDispatch dispatch when action.IsStacked && dispatch.Arms.Any(arm => arm.Action == action.Scope && arm.Edge.Target == route.Invocation) => dispatch.Empty,
						_ => null
					};

					if (empty is null)
						return null;

					var continuation = body.Blocks[target.Ordinal];
					if (enter.Staged is { } stagedValue)
					{
						if (stagedValue != new MirValueId(check.Id, 0) || check.Instructions.Length != 1
							|| check.Instructions[0] is not MirBlockParameter || continuation.Instructions.Length != 1
							|| !repeat.Edge.Arguments.SequenceEqual(new[] { new MirValueId(target, 0) })
							|| !empty.Arguments.SequenceEqual(new[] { stagedValue }))
							return null;
					}
					else if (!check.Instructions.IsEmpty || !continuation.Instructions.IsEmpty || !repeat.Edge.Arguments.IsEmpty || !empty.Arguments.IsEmpty)
						return null;
				}

				var first = body.Blocks[target.Ordinal].Instructions.FirstOrDefault();
				if (enter.Staged is { } staged)
				{
					if (!IsBlock(staged.Block) || staged.Ordinal < 0 || staged.Ordinal >= body.Blocks[staged.Block.Ordinal].Instructions.Length
						|| body.Blocks[staged.Block.Ordinal].Instructions[staged.Ordinal] is not MirValueInstruction value
						|| !MirTypeContracts.SupportsValue(value.Type, body.StorageShapes)
						|| first is not MirCleanupValue resumed || resumed.Invocation != route.Invocation
						|| !resumed.Type.Equals(value.Type) || resumed.Origin != enter.Origin)
						return null;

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
				continue;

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

		return new MirCleanupRouting(continuationValues, registrations.ToDictionary(pair => pair.Key, pair => pair.Value.Register), detachedActivations);

		bool IsBlock(MirBlockId id)
		{
			return ReferenceEquals(id.Revision, body.Revision) && id.Ordinal >= 0 && id.Ordinal < body.Blocks.Length;
		}
	}
}
