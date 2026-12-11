using System.Collections.Immutable;
using Cvolo.Analysis.HIR;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Independently checks required P04 comparisons for known, still-needed
/// direct captured loans. Known possible dependencies on the same root
/// cannot be discarded merely because their exact site is unavailable.
/// This checker does not grant permission outside the selected domain.
/// </summary>
internal static class MirCapturedLoanVerifier
{
	internal static bool IsValid(MirBody body, MirControlFlow flow, MirFlowPosition position, int ordinal, MirBorrow borrow,
		MirReferenceOrigins origins, ImmutableHashSet<MirValueId> liveValues, ImmutableHashSet<HirLocalId> liveSlots)
	{
		if (MirDirectPlace.Resolve(body, borrow.Place) is not { } current || current.Projections.Length != 1)
			return false;

		// The new result is not a prior live handle. A stale value of
		// its static ID may exist in the input of a repeated activation;
		// a still-live slot containing that prior result is not exempt.
		var result = new MirValueId(position.Block, ordinal);
		var facts = liveValues.Where(value => value != result).Select(value => origins.Values.GetValueOrDefault(value))
			.Concat(liveSlots.Select(slot => origins.Locals.GetValueOrDefault(slot)));
		foreach (var fact in facts)
		{
			if (fact is null || !fact.Roots.Contains(current.Local))
				continue;

			// A known possible dependency cannot prove the full finite
			// conflict set when its origin is incomplete or unavailable.
			if (fact is not { IsComplete: true, MayBeExpired: false, DirectLoan: { } site })
				return false;

			// A static identity reused on a backedge is not evidence of
			// a distinct, available captured index in the current activation.
			if (site.Block == position.Block ? site.Ordinal >= ordinal : !flow.Dominates(site.Block, position.Block))
				return false;

			if (body.Blocks[site.Block.Ordinal].Instructions[site.Ordinal] is not MirBorrow previous)
				return false;

			if (!borrow.IsMutable && !previous.IsMutable)
				continue;

			if (MirDirectPlace.Resolve(body, previous.Place) is not { } prior
				|| prior.Local != current.Local || prior.Projections.Length != 1)
				return false;

			if (!previous.CapturesIndex)
				return false;

			if (!current.HasDynamicIndex && !prior.HasDynamicIndex)
			{
				if (current.Relate(prior) == MirLogicalRelation.Identical)
					return false;

				continue;
			}

			if (!borrow.ConflictingLoans.Contains(site))
				return false;
		}

		return true;
	}
}
