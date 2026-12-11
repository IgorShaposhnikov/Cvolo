using System.Collections.Immutable;
using Cvolo.Analysis.HIR;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Checks activation and discharge for lexical defer and finally, including
/// repeated loop activations. Shared cleanup bodies are
/// traversed with the actual invocation context; a resume never branches
/// to another invocation's continuation. Ownership and dynamic targeted
/// registration require the later resource/effect proof.
/// </summary>
internal static class MirCleanupActivationVerifier
{
	private sealed record Invocation(MirBlockId Block, HirRegionId Action, Invocation? Parent);

	private readonly record struct Position(MirBlockId Block, Invocation? ActiveInvocation);

	internal static bool IsValid(MirBody body, IReadOnlyDictionary<HirRegionId, MirScope> scopes)
	{
		var states = new Dictionary<Position, ImmutableArray<HirRegionId>>();
		var pending = new Queue<Position>();
		var visited = new HashSet<MirBlockId>();
		if (!Enqueue(new Position(body.Entry, null), []))
			return false;

		while (pending.TryDequeue(out var position))
		{
			visited.Add(position.Block);
			var block = body.Blocks[position.Block.Ordinal];
			var active = states[position];
			foreach (var instruction in block.Instructions)
			{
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

					if (active.IsEmpty || active[^1] != enter.Action)
						return false;

					active = active.RemoveAt(active.Length - 1);

					var next = new Invocation(block.Id, enter.Action, position.ActiveInvocation);
					if (!Follow(enter.Entry, next, active))
						return false;

					break;
				}

				case MirResumeCleanup resume:
				{
					if (position.ActiveInvocation is not { } invocation || invocation.Action != resume.Action)
						return false;

					var route = resume.Routes.SingleOrDefault(candidate => candidate.Invocation == invocation.Block);
					if (route is null || !Follow(route.Continuation, invocation.Parent, active))
						return false;

					break;
				}

				case MirReturn:
					if (!active.IsEmpty || position.ActiveInvocation is not null)
						return false;

					break;

				default:
					foreach (var edge in MirControlFlow.Successors(block.Terminator))
					{
						if (!Follow(edge, position.ActiveInvocation, active))
							return false;
					}

					break;
			}
		}

		return visited.Count == body.Blocks.Length;

		bool Follow(MirEdge edge, Invocation? invocation, ImmutableArray<HirRegionId> active)
		{
			// A lexical activation cannot survive an exit from its owner.
			if (active.Any(action => scopes[action].Parent is { } owner && edge.ExitedScopes.Contains(owner)))
				return false;

			return Enqueue(new Position(edge.Target, invocation), active);
		}

		bool Enqueue(Position position, ImmutableArray<HirRegionId> active)
		{
			if (states.TryGetValue(position, out var previous))
				return previous.SequenceEqual(active);

			states.Add(position, active);
			pending.Enqueue(position);
			return true;
		}
	}
}
