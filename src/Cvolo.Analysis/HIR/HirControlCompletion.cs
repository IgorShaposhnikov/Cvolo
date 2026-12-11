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
			HirWhile loop => IsEndless(loop.Condition, loop.Body.Id, operations),
			HirFor loop => IsEndless(loop.Condition, loop.Body.Id, operations),
			HirBlock block => CannotCompleteCleanup(block.Body, operations)
				&& (!block.IsBreakTarget || !HasBreak(block.Body.Id, operations)),
			HirSwitch dispatch => (dispatch.TrapUnmatched || dispatch.Arms.Any(arm => arm.VariantOrdinal is null))
				&& dispatch.Arms.All(arm => CannotCompleteCleanup(arm.Body, operations))
				&& !HasBreak(dispatch.Exit, operations),
			HirIf { Else: { } alternative } branch => CannotCompleteCleanup(branch.Then, operations)
				&& CannotCompleteCleanup(alternative, operations),
			_ => false
		};
	}

	/// <summary>
	/// A literal true condition has no false edge. A bound break targeting
	/// this particular loop still permits its normal continuation.
	/// </summary>
	internal static bool IsEndless(HirOperationId condition, HirRegionId body, IReadOnlyList<HirOperation> operations)
	{
		return operations[condition.Ordinal] is HirBoolean { Value: true } && !HasBreak(body, operations);
	}

	/// <summary>
	/// A directly registered ordinary action is executed on fallthrough.
	/// Targeted groups may use a conditional drain, so do not infer an
	/// unconditional exit from a group containing targeted registrations.
	/// </summary>
	internal static bool HasNonreturningFallthrough(HirRegion region, IReadOnlyList<HirOperation> operations)
	{
		return !operations.OfType<HirDefer>().Any(defer => defer.Scope == region.Id && defer.IsTargeted)
			&& region.Statements.Select(id => operations[id.Ordinal]).OfType<HirDefer>()
				.Any(defer => defer.Scope == region.Id && CannotCompleteCleanup(defer.Action, operations));
	}

	private static bool HasBreak(HirRegionId target, IReadOnlyList<HirOperation> operations)
	{
		return operations.OfType<HirJump>().Any(jump => !jump.IsContinue && jump.Target == target);
	}
}
