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

	/// <summary>
	/// Current advancement phase of the replacement transaction.
	/// </summary>
	internal MirReplacementPhase Phase
	{
		get => CurrentPhase;
	}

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
					transaction = new MirReplacementTransaction(
						block.Id,
						ordinal,
						begin.Destination,
						begin.Origin,
						begin.Staged,
						null,
						[],
						begin.Cleanup);

					return true;

				case MirBeginConstructorReplacement begin:
					transaction = new MirReplacementTransaction(
						block.Id,
						ordinal,
						begin.Destination,
						begin.Origin,
						null,
						begin.Selection,
						begin.Arguments,
						begin.Cleanup);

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
			case MirReplacementPhase.Replacing:
				if (instruction is not MirDestroyOld destroy)
					return false;

				if (destroy.Destination != current.Destination)
					return false;

				// Elaboration may omit the old drop only for an explicitly
				// selected no-owner disposition. The bound recipe is
				// independently reconstructed by MirCleanupElaboration.
				if (current.Cleanup == DestinationCleanupPlan.None && !destroy.Operations.IsDefaultOrEmpty)
					return false;

				transaction = current with { CurrentPhase = MirReplacementPhase.OldDischarged };

				return true;

			case MirReplacementPhase.OldDischarged:
				if (instruction is MirInstallReplacement install)
				{
					if (current.Staged != install.Staged)
						return false;

					if (current.Destination != install.Destination)
						return false;

					if (current.Constructor is not null)
						return false;

					transaction = current with { CurrentPhase = MirReplacementPhase.Installed };

					return true;
				}

				if (instruction is MirConstructInto construct)
				{
					if (current.Staged is not null)
						return false;

					if (current.Destination != construct.Destination)
						return false;

					if (!ReferenceEquals(current.Constructor, construct.Selection))
						return false;

					if (!current.Arguments.SequenceEqual(construct.Arguments))
						return false;

					transaction = current with { CurrentPhase = MirReplacementPhase.Installed };

					return true;
				}

				return false;

			case MirReplacementPhase.Installed:
				if (instruction is not MirPublishReplacement publish)
					return false;

				if (publish.Destination != current.Destination)
					return false;

				transaction = null;

				return true;

			default:
				return false;
		}
	}
}
