using System.Collections.Immutable;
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

	private sealed record State(ImmutableArray<HirRegionId> Actions, ImmutableHashSet<MirValueId> Owners, MirArrayStateFlow.Snapshot Arrays);

	internal static bool IsValid(MirBody body, IReadOnlyDictionary<HirRegionId, MirScope> scopes)
	{
		var states = new Dictionary<Position, State>();
		var pending = new Queue<Position>();
		var visited = new HashSet<MirBlockId>();
		var arrayFlow = new MirArrayStateFlow(body, scopes);
		if (!Enqueue(new Position(body.Entry, null), [], ImmutableHashSet<MirValueId>.Empty, MirArrayStateFlow.Snapshot.Empty))
			return false;

		while (pending.TryDequeue(out var position))
		{
			visited.Add(position.Block);
			var block = body.Blocks[position.Block.Ordinal];
			var state = states[position];
			var active = state.Actions;
			var owners = state.Owners;
			var arrays = state.Arrays;
			for (var ordinal = 0; ordinal < block.Instructions.Length; ordinal++)
			{
				var instruction = block.Instructions[ordinal];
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

				if (active.Contains(action))
					return false;

				active = active.Add(action);
			}

			switch (block.Terminator)
			{
				case MirEnterCleanup enter:
				{
					for (var invocation = position.ActiveInvocation; invocation is not null; invocation = invocation.Parent)
					{
						if (invocation.Action == enter.Action)
							return false;
					}

					var owner = scopes[enter.Action].Parent;
					var last = active.Length - 1;
					while (last >= 0 && scopes[active[last]].Parent != owner)
					{
						last--;
					}

					if (last < 0 || active[last] != enter.Action)
						return false;

					active = active.RemoveAt(last);

					if (enter.Staged is { } staged && !Consume(staged, ref owners))
						return false;

					var next = new Invocation(block.Id, enter.Action, position.ActiveInvocation);
					if (!Follow(enter.Entry, next, active, owners, arrays))
						return false;

					break;
				}

				case MirResumeCleanup resume:
				{
					if (position.ActiveInvocation is not { } invocation || invocation.Action != resume.Action)
						return false;

					var route = resume.Routes.SingleOrDefault(candidate => candidate.Invocation == invocation.Block);
					if (route is null || !Follow(route.Continuation, invocation.Parent, active, owners, arrays))
						return false;

					break;
				}

				case MirReturn returned:
					if (returned.Value is { } value && !Consume(value, ref owners))
						return false;

					if (!active.IsEmpty || position.ActiveInvocation is not null || !owners.IsEmpty)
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
						if (!Follow(edge, position.ActiveInvocation, active, owners, arrayFlow.Refine(block.Terminator, edge, arrays)))
							return false;
					}

					break;
			}
		}

		// Availability is checked on the fixed point, not an incomplete
		// predecessor state encountered while visiting a loop or join.
		foreach (var (position, state) in states)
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

		return visited.Count == body.Blocks.Length;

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

		bool Follow(MirEdge edge, Invocation? invocation, ImmutableArray<HirRegionId> active, ImmutableHashSet<MirValueId> owners, MirArrayStateFlow.Snapshot arrays)
		{
			// A lexical activation cannot survive an exit from its owner.
			if (active.Any(action => scopes[action].Parent is { } owner && edge.ExitedScopes.Contains(owner)))
				return false;

			foreach (var operand in edge.Arguments)
			{
				if (!Consume(operand, ref owners))
					return false;
			}

			return Enqueue(new Position(edge.Target, invocation), active, owners, arrayFlow.Follow(edge, arrays));
		}

		bool Enqueue(Position position, ImmutableArray<HirRegionId> active, ImmutableHashSet<MirValueId> owners, MirArrayStateFlow.Snapshot arrays)
		{
			if (states.TryGetValue(position, out var previous))
			{
				if (!previous.Actions.SequenceEqual(active) || !previous.Owners.SetEquals(owners))
					return false;

				var joined = previous.Arrays.Join(arrays);
				if (previous.Arrays.Equivalent(joined))
					return true;

				states[position] = previous with { Arrays = joined };
			}
			else
			{
				states.Add(position, new State(active, owners, arrays));
			}

			pending.Enqueue(position);
			return true;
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
			_ => []
		};
	}
}
