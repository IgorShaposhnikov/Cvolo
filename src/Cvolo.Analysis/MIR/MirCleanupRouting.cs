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
	private readonly Dictionary<HirRegionId, ImmutableArray<HirLocalId>> _captures;

	private MirCleanupRouting(Dictionary<MirBlockId, (MirBlockId Invocation, TypeIdentity Type, HirOrigin Origin)> continuationValues,
		Dictionary<HirRegionId, ImmutableArray<HirLocalId>> captures)
	{
		_continuationValues = continuationValues;
		_captures = captures;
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
			if (_captures.TryGetValue(scopePath[index], out var captures) && !captures.Contains(local))
				return false;
		}

		return true;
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

		foreach (var action in actions.Values.Where(action => action.IsCounted))
		{
			if (action.Registration is null || actions.Values.Count(candidate => scopes[candidate.Scope].Parent == scopes[action.Scope].Parent) != 1)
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
					|| (owner != block.Scope || action.IsCounted) && !register.Captures.IsEmpty
					|| action.IsCounted && owner == block.Scope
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

				case MirEnterCleanup enter:
					if (!actions.TryGetValue(enter.Action, out var entered) || enter.Entry.Target != entered.Entry
						|| enter.Entry.Arguments.IsDefault || !enter.Entry.Arguments.IsEmpty
						|| enter.Entry.EnteredScopes.IsDefault || !enter.Entry.EnteredScopes.Contains(enter.Action))
						return null;

					invocations.Add(block.Id, enter);
					break;

				case MirResumeCleanup resume:
					if (!actions.ContainsKey(resume.Action) || resume.Action != block.Scope || resume.Routes.IsDefaultOrEmpty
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

		if (resumes.Count != actions.Count || registrations.Count != actions.Values.Count(action => action.Registration.HasValue)
			|| finallyActivations.Count != actions.Values.Count(action => action.Registration is null))
			return null;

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
			var (resumeBlock, resume) = resumes[action.Scope];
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

				if (!action.IsCounted && registrations.TryGetValue(action.Scope, out var registration) && !flow.Dominates(registration.Block, route.Invocation)
					|| finallyActivations.TryGetValue(action.Scope, out var activation) && !flow.Dominates(activation, route.Invocation))
					return null;

				if (action.IsCounted)
				{
					if (flow.Predecessors(route.Invocation) is not { Count: 1 } incoming
						|| body.Blocks[incoming[0].Ordinal].Terminator is not MirDeferPending pending || pending.Action != action.Scope
						|| pending.Pending.Target != route.Invocation
						|| body.Blocks[target.Ordinal].Terminator is not MirGoto repeat || repeat.Edge.Target != incoming[0])
						return null;

					var check = body.Blocks[incoming[0].Ordinal];
					var continuation = body.Blocks[target.Ordinal];
					if (enter.Staged is { } stagedValue)
					{
						if (stagedValue != new MirValueId(check.Id, 0) || check.Instructions.Length != 1
							|| check.Instructions[0] is not MirBlockParameter || continuation.Instructions.Length != 1
							|| !repeat.Edge.Arguments.SequenceEqual(new[] { new MirValueId(target, 0) })
							|| !pending.Empty.Arguments.SequenceEqual(new[] { stagedValue }))
							return null;
					}
					else if (!check.Instructions.IsEmpty || !continuation.Instructions.IsEmpty || !repeat.Edge.Arguments.IsEmpty || !pending.Empty.Arguments.IsEmpty)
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

		return new MirCleanupRouting(continuationValues, registrations.ToDictionary(pair => pair.Key, pair => pair.Value.Register.Captures));

		bool IsBlock(MirBlockId id)
		{
			return ReferenceEquals(id.Revision, body.Revision) && id.Ordinal >= 0 && id.Ordinal < body.Blocks.Length;
		}
	}
}
