using Cvolo.Analysis.HIR;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Synthetic non-returning panic contract. The panic block must terminate
/// through a trap terminator with no normal continuation; cleanup or return
/// paths cannot be entered by fallthrough.
/// </summary>
internal sealed record MirPanicPlan(HirOrigin Origin, string HandlerIdentity, MirBlockId PanicBlock);

/// <summary>
/// Validates panic plans against the exact graph revision and the terminal
/// trap contract. A missing handler identity is rejected instead of being
/// replaced by an implicit default.
/// </summary>
internal static class MirPanicPlanValidator
{
	internal static bool IsValid(MirBody body, MirPanicPlan plan)
	{
		if (plan is null || string.IsNullOrWhiteSpace(plan.HandlerIdentity) || plan.Origin is null)
			return false;

		if (!body.Scopes.Any(scope => scope.Origin.FilePath == plan.Origin.FilePath)
			|| !ReferenceEquals(plan.PanicBlock.Revision, body.Revision)
			|| plan.PanicBlock.Ordinal < 0 || plan.PanicBlock.Ordinal >= body.Blocks.Length)
			return false;

		var block = body.Blocks[plan.PanicBlock.Ordinal];

		return block.Terminator is MirTrap && !MirControlFlow.Successors(block.Terminator).Any();
	}
}
