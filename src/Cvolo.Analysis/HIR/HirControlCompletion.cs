namespace Cvolo.Analysis.HIR;

/// <summary>
/// Conservative completion proof for already bound cleanup regions.
/// Only structured nonreturning paths are recognized. A call without
/// a verified nonreturn contract is never treated as terminating.
/// </summary>
internal static class HirControlCompletion
{
	/// <summary>
	/// Checks whether the region's final operation proves the cleanup cannot complete normally.
	/// </summary>
	internal static bool CannotCompleteCleanup(HirRegion region, IReadOnlyList<HirOperation> operations)
	{
		if (region.Statements.IsEmpty)
		{
			return false;
		}

		var lastOperation = operations[region.Statements[^1].Ordinal];

		return lastOperation switch
		{
			HirWhile loop => IsEndless(loop.Condition, loop.Body, operations),
			HirFor loop => IsEndless(loop.Condition, loop.Body, operations),
			HirBlock block => IsNonCompletingBlock(block, operations),
			HirSwitch dispatch => IsNonCompletingSwitch(dispatch, operations),
			HirIf { Else: { } alternative } branch => AreBranchesNonCompleting(branch.Then, alternative, operations),
			_ => false
		};
	}

	/// <summary>
	/// Checks whether a single block's body cannot complete and its break target remains closed.
	/// </summary>
	private static bool IsNonCompletingBlock(HirBlock block, IReadOnlyList<HirOperation> operations)
	{
		if (!CannotCompleteCleanup(block.Body, operations))
		{
			return false;
		}

		if (!block.IsBreakTarget)
		{
			return true;
		}

		return !HasCompletingBreak(block.Body.Id, [block.Body], operations);
	}

	/// <summary>
	/// Checks whether every switch arm cannot complete and no jump completes the dispatch exit.
	/// </summary>
	private static bool IsNonCompletingSwitch(HirSwitch dispatch, IReadOnlyList<HirOperation> operations)
	{
		if (!dispatch.TrapUnmatched)
		{
			var hasDefaultArm = dispatch.Arms.Any(arm => arm.VariantOrdinal is null);
			if (!hasDefaultArm)
			{
				return false;
			}
		}

		if (!dispatch.Arms.All(arm => CannotCompleteCleanup(arm.Body, operations)))
		{
			return false;
		}

		return !HasCompletingBreak(dispatch.Exit, dispatch.Arms.Select(arm => arm.Body), operations);
	}

	/// <summary>
	/// Checks whether both branches of a conditional cannot complete.
	/// </summary>
	private static bool AreBranchesNonCompleting(HirRegion thenBranch, HirRegion elseBranch,
		IReadOnlyList<HirOperation> operations)
	{
		if (!CannotCompleteCleanup(thenBranch, operations))
		{
			return false;
		}

		return CannotCompleteCleanup(elseBranch, operations);
	}

	/// <summary>
	/// A literal true condition has no false edge. Only a break that can
	/// finish the exited scopes permits a normal continuation.
	/// </summary>
	internal static bool IsEndless(HirOperationId condition, HirRegion body, IReadOnlyList<HirOperation> operations)
	{
		if (operations[condition.Ordinal] is not HirBoolean { Value: true })
		{
			return false;
		}

		return !HasCompletingBreak(body.Id, [body], operations);
	}

	/// <summary>
	/// A direct registration is executed on fallthrough. A registration
	/// anchored here from a child region may require a dynamic drain;
	/// do not assume the drain has no empty edge in that case.
	/// </summary>
	internal static bool HasNonreturningFallthrough(HirRegion region, IReadOnlyList<HirOperation> operations)
	{
		if (!HasOnlyDirectRegistrations(region, operations))
		{
			return false;
		}

		return region.Statements
			.Select(id => operations[id.Ordinal])
			.OfType<HirDefer>()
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
		var possible = operations
			.OfType<HirJump>()
			.Where(jump => !jump.IsContinue && jump.Target == target)
			.Select(jump => jump.Id)
			.ToHashSet();

		if (possible.Count == 0)
		{
			return false;
		}

		foreach (var region in regions)
		{
			Visit(region, false);
		}

		return possible.Count != 0;

		// <summary>
		// Walks one region in source order and removes jumps that a blocking
		// registration or enclosing finally prevents from completing.
		// </summary>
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
						{
							Visit(alternative, blocked);
						}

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
						var blockedByFinally = IsBlockedByFinally(attempt, blocked, operations);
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

	/// <summary>
	/// Checks whether a try attempt's finally region blocks completion, including
	/// an already blocked outer state.
	/// </summary>
	private static bool IsBlockedByFinally(HirTry attempt, bool blocked, IReadOnlyList<HirOperation> operations)
	{
		if (blocked)
		{
			return true;
		}

		if (attempt.Finally is not { } cleanup)
		{
			return false;
		}

		return CannotCompleteCleanup(cleanup, operations);
	}

	/// <summary>
	/// Checks that every defer anchored to the region is listed directly in its statements.
	/// </summary>
	private static bool HasOnlyDirectRegistrations(HirRegion region, IReadOnlyList<HirOperation> operations)
	{
		var hasIndirectRegistration = operations
			.OfType<HirDefer>()
			.Any(defer => defer.Scope == region.Id && !region.Statements.Contains(defer.Id));

		return !hasIndirectRegistration;
	}

	/// <summary>
	/// Checks whether a defer anchored to the region prevents the region's exit from completing.
	/// </summary>
	private static bool BlocksExit(HirDefer defer, HirRegionId region, IReadOnlyList<HirOperation> operations)
	{
		if (defer.Scope != region)
		{
			return false;
		}

		return CannotCompleteCleanup(defer.Action, operations);
	}
}
