namespace Cvolo.Analysis.HIR;

/// <summary>
/// Conservative completion proof for already bound cleanup regions.
/// Only structured nonreturning paths are recognized. A call without
/// a verified nonreturn contract is never treated as terminating.
/// </summary>
internal static class HirControlCompletion
{
	internal static bool CannotCompleteCleanup(HirRegion region, IReadOnlyList<HirOperation> operations)
	{
		if (region.Statements.IsEmpty)
			return false;

		return operations[region.Statements[^1].Ordinal] switch
		{
			HirWhile loop => IsEndless(loop, operations),
			HirBlock { IsBreakTarget: false } block => CannotCompleteCleanup(block.Body, operations),
			HirIf { Else: { } alternative } branch => CannotCompleteCleanup(branch.Then, operations)
				&& CannotCompleteCleanup(alternative, operations),
			_ => false
		};
	}

	/// <summary>
	/// A literal true condition has no false edge. A bound break targeting
	/// this particular loop still permits its normal continuation.
	/// </summary>
	internal static bool IsEndless(HirWhile loop, IReadOnlyList<HirOperation> operations)
	{
		return operations[loop.Condition.Ordinal] is HirBoolean { Value: true }
			&& !operations.OfType<HirJump>().Any(jump => !jump.IsContinue && jump.Target == loop.Body.Id);
	}
}
