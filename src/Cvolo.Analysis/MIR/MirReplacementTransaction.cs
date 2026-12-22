using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Ownership;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// The admitted replacement family is an indivisible local instruction
/// interval, with a staged value or selected constructor arguments.
/// Its authority belongs only to this begin site and evaluated target.
/// Normal completion cannot be inferred from the destination type or
/// from the presence of a destructor call in a recipe.
/// </summary>
internal sealed record MirReplacementTransaction(MirBlockId Block, int BeginOrdinal, MirPlaceId Destination, HirOrigin Origin,
	MirValueId? Staged, HirCallSelection? Constructor, ImmutableArray<MirValueId> Arguments, DestinationCleanupPlan Cleanup)
{
	private MirReplacementPhase CurrentPhase { get; init; } = MirReplacementPhase.Replacing;
	internal MirReplacementPhase Phase => CurrentPhase;
	internal MirReplacementOtherDisposition OtherDisposition { get; init; } = MirReplacementOtherDisposition.None;

	/// <summary>
	/// Checks the actual instruction stream in the activation traversal,
	/// independently of the structural pattern recognition. Old cleanup
	/// and installation are separate events, and only publication closes
	/// the scoped authority. A skipped old cleanup is still an explicit
	/// disposition event; no instruction can interleave ordinary access.
	/// This is a normal-continuation proof for the admitted MIR interval,
	/// not an interprocedural proof of callback or child-drop effects.
	/// </summary>
	internal static bool Advance(MirBlock block, int ordinal, ref MirReplacementTransaction? transaction)
	{
		var instruction = block.Instructions[ordinal];
		if (transaction is null)
		{
			switch (instruction)
			{
				case MirBeginReplacement begin:
					transaction = new MirReplacementTransaction(block.Id, ordinal, begin.Destination, begin.Origin,
						begin.Staged, null, [], begin.Cleanup);
					return true;

				case MirBeginConstructorReplacement begin:
					transaction = new MirReplacementTransaction(block.Id, ordinal, begin.Destination, begin.Origin,
						null, begin.Selection, begin.Arguments, begin.Cleanup);
					return true;

				case MirDestroyOld or MirInstallReplacement or MirConstructInto or MirPublishReplacement:
					return false;

				default:
					return true;
			}
		}

		var current = transaction;
		if (current.Block != block.Id || instruction.Origin != current.Origin)
			return false;

		switch (current.CurrentPhase)
		{
			case MirReplacementPhase.Replacing when instruction is MirDestroyOld destroy && destroy.Destination == current.Destination:
				// Elaboration may omit the old drop only for an explicitly
				// selected no-owner disposition. The bound recipe is
				// independently reconstructed by MirCleanupElaboration.
				if (current.Cleanup == DestinationCleanupPlan.None && !destroy.Operations.IsDefaultOrEmpty)
					return false;

				transaction = current with { CurrentPhase = MirReplacementPhase.OldDischarged };
				return true;

			case MirReplacementPhase.OldDischarged when instruction is MirInstallReplacement install
				&& current.Staged == install.Staged && current.Destination == install.Destination && current.Constructor is null:
				transaction = current with { CurrentPhase = MirReplacementPhase.Installed };
				return true;

			case MirReplacementPhase.OldDischarged when instruction is MirConstructInto construct
				&& current.Staged is null && current.Destination == construct.Destination
				&& ReferenceEquals(current.Constructor, construct.Selection) && current.Arguments.SequenceEqual(construct.Arguments):
				transaction = current with { CurrentPhase = MirReplacementPhase.Installed };
				return true;

			case MirReplacementPhase.Installed when instruction is MirPublishReplacement publish && publish.Destination == current.Destination:
				transaction = null;
				return true;

			default:
				return false;
		}
	}
}
