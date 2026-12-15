using System.Collections.Immutable;
using Cvolo.Analysis.HIR;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Selects one jointly verified set of independent backing releases.
/// The callback validates the entire proposed set on the actual graph.
/// Failed trials cannot publish receipts. The usual all-owner proof
/// takes one trial; the fallback is bounded by the number of candidates,
/// not an enumeration of all owner subsets.
/// </summary>
internal static class MirPrivateReleaseSelection
{
	internal static ImmutableHashSet<HirLocalId>? Select(ImmutableHashSet<HirLocalId> strict,
		ImmutableHashSet<HirLocalId> expanded, Func<ImmutableHashSet<HirLocalId>, bool, bool> verify, bool allowUnresolvedOnly)
	{
		if (!strict.IsSubsetOf(expanded))
			return null;

		var hasConfinement = !expanded.SetEquals(strict);
		if (hasConfinement && verify(expanded, true))
			return expanded;

		if (!strict.IsEmpty && verify(strict, false))
		{
			// Preserve the already established strict program. Any
			// expansion must re-establish all previously selected owners.
			return Extend(strict, expanded.Except(strict), hasConfinement);
		}

		// Even the strict candidates may include a failing owner. Build
		// an independent subset in deterministic declaration order.
		var selected = Extend(ImmutableHashSet<HirLocalId>.Empty, strict, false);
		if (hasConfinement)
			selected = Extend(selected, expanded.Except(strict), true);

		if (!selected.IsEmpty)
			return selected;

		// A successful empty selection still records active unresolved
		// reservations, but does not authorize any backing release.
		return allowUnresolvedOnly && verify(selected, false) ? selected : null;

		ImmutableHashSet<HirLocalId> Extend(ImmutableHashSet<HirLocalId> current, IEnumerable<HirLocalId> candidates, bool useConfinement)
		{
			foreach (var owner in candidates.OrderBy(owner => owner.Ordinal))
			{
				var next = current.Add(owner);
				if (verify(next, useConfinement))
					current = next;
			}

			return current;
		}
	}
}
