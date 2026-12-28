using System.Collections.Immutable;
using Cvolo.Analysis.HIR;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Shared lexical edge construction and checking. Callers supply an already
/// validated scope tree; no source label lookup or cleanup selection occurs here.
/// </summary>
internal static class MirScopeTransitions
{
	/// <summary>
	/// Collects the scope chain from the supplied region up to the root.
	/// </summary>
	internal static ImmutableArray<HirRegionId> ExitPath(IReadOnlyDictionary<HirRegionId, MirScope> scopes, HirRegionId from)
	{
		var path = ImmutableArray.CreateBuilder<HirRegionId>();

		for (HirRegionId? scope = from; scope is { } current; scope = scopes[current].Parent)
		{
			path.Add(current);
		}

		return path.ToImmutable();
	}

	/// <summary>
	/// Builds the lexical edge between two scopes by excluding their common
	/// ancestor suffix and ordering entry scopes from outermost to innermost.
	/// </summary>
	internal static MirEdge Between(IReadOnlyDictionary<HirRegionId, MirScope> scopes, HirRegionId from,
		HirRegionId to, MirBlockId target)
	{
		var exits = ExitPath(scopes, from);
		var entries = ExitPath(scopes, to);
		var exitCount = exits.Length;
		var entryCount = entries.Length;

		while (exitCount > 0 && entryCount > 0 && exits[exitCount - 1] == entries[entryCount - 1])
		{
			exitCount--;
			entryCount--;
		}

		return new MirEdge(
			target,
			exits
				.Take(exitCount)
				.ToImmutableArray(),
			entries
				.Take(entryCount)
				.Reverse()
				.ToImmutableArray());
	}
}
