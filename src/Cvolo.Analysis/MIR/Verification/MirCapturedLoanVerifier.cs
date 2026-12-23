using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Ownership;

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
		if (MirDirectPlace.Resolve(body, borrow.Place) is not { } current || !IsCapturedPath(current))
			return false;

		// The new result is not a prior live handle. A stale value of
		// its static ID may exist in the input of a repeated activation;
		// a still-live slot containing that prior result is not exempt.
		var result = new MirValueId(position.Block, ordinal);
		var facts = liveValues.Where(value => value != result).Select(value => origins.Values.GetValueOrDefault(value))
			.Concat(liveSlots.Select(slot => origins.Locals.GetValueOrDefault(slot)))
			.Concat(origins.PendingCaptures.Values)
			.Concat(origins.Suspended.Values);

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
				|| prior.Local != current.Local || !IsCapturedPath(prior))
				return false;

			if (!previous.CapturesIndex)
				return false;

			// Field suffixes are selected logical ordinals. Sibling regions
			// cannot overlap even if the evaluated indices are equal.
			if (CapturedIndexLoan.AreFieldsDisjoint(FieldPath(current), FieldPath(prior)))
				continue;

			if (!current.HasDynamicIndex && !prior.HasDynamicIndex)
			{
				if (current.Projections[0].Ordinal == prior.Projections[0].Ordinal)
					return false;

				continue;
			}

			if (!borrow.ConflictingLoans.Contains(site))
				return false;
		}

		return true;
	}

	/// <summary>
	/// Captured roots are the finite local backings selected by P04.
	/// This set is computed once for the verified body, not per call.
	/// </summary>
	internal static ImmutableHashSet<HirLocalId> CapturedRoots(MirBody body)
	{
		return body.Blocks.SelectMany(block => block.Instructions.OfType<MirBorrow>())
			.Where(borrow => borrow.CapturesIndex)
			.Select(borrow => MirDirectPlace.Resolve(body, borrow.Place))
			.OfType<MirDirectPlace>().Select(place => place.Local).ToImmutableHashSet();
	}

	/// <summary>
	/// A reference-bearing argument with a known captured dependency may
	/// cross only the checked non-retaining call boundary. The exact
	/// evaluated loan must survive loads, qualification and reborrowing.
	/// A missing body proof or a partial origin is not sufficient.
	/// </summary>
	internal static bool VerifyCallRetention(MirBody body, MirInstruction instruction, MirReferenceOrigins origins,
		ImmutableHashSet<HirLocalId> capturedRoots, MirCallEffects? effects)
	{
		if (capturedRoots.IsEmpty || instruction is not (MirInvoke or MirNativeInvoke or MirDelegateInvoke or MirOptionalInvoke
			or MirIteratorInvoke or MirIntrinsic or MirConstruct or MirConstructInto or MirBeginConstructorReplacement))
			return true;

		foreach (var argument in MirOperandUses.Values(body, instruction))
		{
			if (!origins.Values.TryGetValue(argument, out var fact) || !fact.Roots.Overlaps(capturedRoots))
				continue;

			if (instruction is not MirInvoke { Receiver: null } call
				|| call.Arguments.Length != 1 || call.Arguments[0] != argument
				|| fact is not { IsComplete: true, MayBeExpired: false, DirectLoan: { } site }
				|| body.Blocks[site.Block.Ordinal].Instructions[site.Ordinal] is not MirBorrow { CapturesIndex: true }
				|| effects?.ProvesNonRetainingLoanCall(body, call) != true)
				return false;
		}

		return true;
	}

	/// <summary>
	/// Only one evaluated array index followed by ordinary struct fields
	/// participates in this bounded proof.
	/// </summary>
	private static bool IsCapturedPath(MirDirectPlace place)
	{
		return !place.Projections.IsEmpty
			&& place.Projections[0].Kind is MirProjectionKind.FixedIndex or MirProjectionKind.DynamicIndex
			&& place.Projections.Skip(1).All(projection => projection.Kind == MirProjectionKind.Field);
	}

	/// <summary>
	/// Extracts the already verified field suffix independently of the index.
	/// </summary>
	private static ImmutableArray<int> FieldPath(MirDirectPlace place)
	{
		return [.. place.Projections.Skip(1).Select(projection => projection.Ordinal)];
	}
}
