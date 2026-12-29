using Cvolo.Analysis.Effects;
using Cvolo.Analysis.Ownership;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Verifies that every operation observed in a MIR graph consumes the shared
/// ownership and effect permission tables. Missing or unresolved permissions
/// reject the graph rather than authorizing an implicit default.
/// </summary>
internal static class MirOwnershipPolicyVerifier
{
	/// <summary>
	/// Checks that both policy tables are closed and forbid shared borrowing.
	/// </summary>
	internal static bool IsClosed()
	{
		if (!OwnershipPolicyTable.IsClosed())
			return false;

		if (!EffectPolicyTable.IsClosed())
			return false;

		if (OwnershipPolicyTable.IsPermitted(OwnershipOperationFamily.SharedBorrow))
			return false;

		if (EffectPolicyTable.IsPermitted(EffectOperationFamily.SharedBorrowEffect))
			return false;

		return true;
	}

	/// <summary>
	/// Checks that every instruction and terminator of the graph has permitted
	/// ownership and effect classifications.
	/// </summary>
	internal static bool IsValid(MirBody body)
	{
		if (body is null || !IsClosed())
		{
			return false;
		}

		foreach (var block in body.Blocks)
		{
			foreach (var instruction in block.Instructions)
			{
				var ownership = OwnershipPolicyTable.Classify(instruction);
				var effect = EffectPolicyTable.Classify(instruction);
				if (!OwnershipPolicyTable.IsPermitted(ownership) || !EffectPolicyTable.IsPermitted(effect))
				{
					return false;
				}
			}

			var terminatorOwnership = OwnershipPolicyTable.Classify(block.Terminator);
			var terminatorEffect = EffectPolicyTable.Classify(block.Terminator);
			if (!OwnershipPolicyTable.IsPermitted(terminatorOwnership) || !EffectPolicyTable.IsPermitted(terminatorEffect))
			{
				return false;
			}
		}

		return true;
	}
}
