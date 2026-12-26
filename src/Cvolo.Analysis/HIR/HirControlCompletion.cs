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
			HirWhile loop => IsEndless(loop.Condition, loop.Body, operations),
			HirFor loop => IsEndless(loop.Condition, loop.Body, operations),
			HirBlock block => CannotCompleteCleanup(block.Body, operations)
				&& (!block.IsBreakTarget || !HasCompletingBreak(block.Body.Id, [block.Body], operations)),
			HirSwitch dispatch => (dispatch.TrapUnmatched || dispatch.Arms.Any(arm => arm.VariantOrdinal is null))
				&& dispatch.Arms.All(arm => CannotCompleteCleanup(arm.Body, operations))
				&& !HasCompletingBreak(dispatch.Exit, dispatch.Arms.Select(arm => arm.Body), operations),
			HirIf { Else: { } alternative } branch => CannotCompleteCleanup(branch.Then, operations)
				&& CannotCompleteCleanup(alternative, operations),
			_ => false
		};
	}

	/// <summary>
	/// A literal true condition has no false edge. Only a break that can
	/// finish the exited scopes permits a normal continuation.
	/// </summary>
	internal static bool IsEndless(HirOperationId condition, HirRegion body, IReadOnlyList<HirOperation> operations)
	{
		return operations[condition.Ordinal] is HirBoolean { Value: true }
			&& !HasCompletingBreak(body.Id, [body], operations);
	}

	/// <summary>
	/// A direct registration is executed on fallthrough. A registration
	/// anchored here from a child region may require a dynamic drain;
	/// do not assume the drain has no empty edge in that case.
	/// </summary>
	internal static bool HasNonreturningFallthrough(HirRegion region, IReadOnlyList<HirOperation> operations)
	{
		return HasOnlyDirectRegistrations(region, operations)
			&& region.Statements.Select(id => operations[id.Ordinal]).OfType<HirDefer>()
				.Any(defer => BlocksExit(defer, region.Id, operations));
	}

	/// <summary>
	/// Discard a candidate break only when a preceding registration in
	/// a scope it exits, or an enclosing finally, is proven nonreturning.
	/// Keep unclassified jumps conservative. In particular, a registration
	/// in a sibling branch or after a jump cannot block that jump.
	/// </summary>
	internal static bool HasCompletingBreak(HirRegionId target, IEnumerable<HirRegion> regions, IReadOnlyList<HirOperation> operations)
	{
		var possible = operations.OfType<HirJump>()
			.Where(jump => !jump.IsContinue && jump.Target == target)
			.Select(jump => jump.Id)
			.ToHashSet();

		if (possible.Count == 0)
			return false;

		foreach (var region in regions)
		{
			Visit(region, false);
		}

		return possible.Count != 0;

		void Visit(HirRegion region, bool blocked)
		{
			var direct = HasOnlyDirectRegistrations(region, operations);

			foreach (var id in region.Statements)
			{
				switch (operations[id.Ordinal])
				{
					case HirJump jump when blocked:
						possible.Remove(jump.Id);
						break;

					case HirDefer defer when direct && BlocksExit(defer, region.Id, operations):
						blocked = true;
						break;

					case HirBlock block:
						Visit(block.Body, blocked);
						break;

					case HirIf branch:
						Visit(branch.Then, blocked);
						if (branch.Else is { } alternative)
							Visit(alternative, blocked);
						break;

					case HirWhile loop:
						Visit(loop.Body, blocked);
						break;

					case HirFor loop:
						Visit(loop.Body, blocked);
						break;

					case HirForeach loop:
						Visit(loop.Body, blocked);
						break;

					case HirSwitch dispatch:
						foreach (var arm in dispatch.Arms)
						{
							Visit(arm.Body, blocked);
						}
						break;

					case HirTry attempt:
						var blockedByFinally = blocked || attempt.Finally is { } cleanup && CannotCompleteCleanup(cleanup, operations);
						Visit(attempt.Body, blockedByFinally);

						foreach (var handler in attempt.Catches)
						{
							Visit(handler.Body, blockedByFinally);
						}

						break;

					case HirCatchDiscard catcher:
						Visit(catcher.Handler, blocked);
						break;
				}
			}
		}
	}

	private static bool HasOnlyDirectRegistrations(HirRegion region, IReadOnlyList<HirOperation> operations)
	{
		return !operations.OfType<HirDefer>().Any(defer => defer.Scope == region.Id && !region.Statements.Contains(defer.Id));
	}

	private static bool BlocksExit(HirDefer defer, HirRegionId region, IReadOnlyList<HirOperation> operations)
	{
		return defer.Scope == region && CannotCompleteCleanup(defer.Action, operations);
	}
}
