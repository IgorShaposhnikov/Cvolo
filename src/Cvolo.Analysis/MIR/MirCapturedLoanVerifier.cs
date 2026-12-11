using System.Collections.Immutable;
using Cvolo.Analysis.HIR;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Independently checks required P04 comparisons for known, still-needed
/// direct captured loans. Unknown origins, non-dominating alternatives
/// and reborrow projections need a separate proof; this checker neither
/// grants them permission nor invents a comparison operand.
/// </summary>
internal static class MirCapturedLoanVerifier
{
	internal static bool IsValid(MirBody body, MirControlFlow flow, MirFlowPosition position, int ordinal, MirBorrow borrow,
		MirReferenceOrigins origins, ImmutableHashSet<MirValueId> liveValues, ImmutableHashSet<HirLocalId> liveSlots)
	{
		if (MirDirectPlace.Resolve(body, borrow.Place) is not { } current || current.Projections.Length != 1)
			return true;

		var facts = liveValues.Select(value => origins.Values.GetValueOrDefault(value))
			.Concat(liveSlots.Select(slot => origins.Locals.GetValueOrDefault(slot)));
		foreach (var fact in facts)
		{
			if (fact is not { IsComplete: true, MayBeExpired: false, DirectLoan: { } site } || !fact.Roots.Contains(current.Local))
				continue;

			// A static identity reused on a backedge is not evidence of
			// a distinct, available captured index in the current activation.
			if (site.Block == position.Block ? site.Ordinal >= ordinal : !flow.Dominates(site.Block, position.Block))
				continue;

			if (body.Blocks[site.Block.Ordinal].Instructions[site.Ordinal] is not MirBorrow { CapturesIndex: true } previous
				|| !borrow.IsMutable && !previous.IsMutable
				|| MirDirectPlace.Resolve(body, previous.Place) is not { } prior
				|| prior.Local != current.Local || prior.Projections.Length != 1)
				continue;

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
