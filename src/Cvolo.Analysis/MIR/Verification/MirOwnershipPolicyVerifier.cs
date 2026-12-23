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
	internal static bool IsClosed()
	{
		return OwnershipPolicyTable.IsClosed()
			&& EffectPolicyTable.IsClosed()
			&& !OwnershipPolicyTable.IsPermitted(OwnershipOperationFamily.SharedBorrow)
			&& !EffectPolicyTable.IsPermitted(EffectOperationFamily.SharedBorrowEffect);
	}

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
