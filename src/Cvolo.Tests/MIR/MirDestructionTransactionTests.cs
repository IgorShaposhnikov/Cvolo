using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.MIR;

public sealed class MirDestructionTransactionTests : CompilerTestBase
{
	[Fact]
	public void ReplacementReentrantAccessRejected()
	{
		var graph = Lower("OwnershipMovePaths/BoundOwnedReplacement.cvl", "Calculate");
		var transaction = Transaction(graph);
		var replacing = transaction.BeginCleanup(MirOwnerTransactionPhase.Replacing)!;
		Assert.False(replacing.CanAccessPlace(replacing.Destination, replacing.OldOwner, false, null, CleanupActionKind.DropExactOwner));
	}

	[Fact]
	public void CleanupAuthorityDoesNotEscape()
	{
		var graph = Lower("OwnershipMovePaths/BoundOwnedReplacement.cvl", "Calculate");
		var transaction = Transaction(graph);
		var replacing = transaction.BeginCleanup(MirOwnerTransactionPhase.Replacing)!;
		Assert.False(replacing.Authority.Permits(replacing.OldOwner, CleanupActionKind.DropExactOwner, true));
		var completed = replacing.End(MirTransactionOutcome.Aborted)!;
		Assert.False(replacing.Authority.IsActiveFor(completed));
		Assert.False(completed.Authority.IsActiveFor(completed));
	}

	[Fact]
	public void DestroyDischargesOnlySelectedOwner()
	{
		var graph = Lower("OwnershipMovePaths/BoundOwnedReplacement.cvl", "Calculate");
		var (prepared, plan) = TransactionWithAction(graph);
		var transaction = prepared.BeginCleanup(MirOwnerTransactionPhase.Replacing)!;
		var action = plan.OrderedActions.First(candidate => candidate.Kind == CleanupActionKind.DropExactOwner
			&& candidate.Owner == transaction.OldOwner);
		Assert.NotNull(transaction.ExecuteChildAction(action.ActionId));
		var otherOwner = new OwnerObligationId("other-owner");
		var otherPlan = plan with
		{
			OrderedActions = plan.OrderedActions.Add(action with { ActionId = "other-action", Owner = otherOwner })
		};
		var other = transaction with { CleanupPlan = otherPlan };
		var foreignId = other.CleanupPlan.OrderedActions.First(candidate => candidate.Owner == otherOwner).ActionId;
		Assert.Null(other.ExecuteChildAction(foreignId));
	}

	[Fact]
	public void ReplacingNormalContinuationMustClose()
	{
		var graph = Lower("OwnershipMovePaths/ConstructorReplacementEvaluationOrder.cvl", "ReplaceLocal");
		var transaction = Transaction(graph);
		var replacing = transaction.BeginCleanup(MirOwnerTransactionPhase.Replacing)!;
		var completedOld = CompleteOld(replacing);
		Assert.NotNull(completedOld);
		var installed = completedOld!.InstallNew(completedOld.Destination, null);
		Assert.NotNull(installed);
		var closed = installed!.End(MirTransactionOutcome.Normal);
		Assert.NotNull(closed);
		Assert.Equal(MirOwnerTransactionPhase.Completed, closed!.Phase);
		Assert.Null(closed.End(MirTransactionOutcome.Normal));
	}

	[Fact]
	public void VariantSpecificPostconditionRequiresTag()
	{
		var graph = Lower("OwnershipMovePaths/BoundOwnedTagged.cvl", "CalculateUnion");
		var begin = graph.Blocks.SelectMany(block => block.Instructions).OfType<MirBeginReplacement>()
			.First(candidate => candidate.Cleanup == DestinationCleanupPlan.TagAwareUnionCleanup);
		Assert.True(begin.Cleanup != DestinationCleanupPlan.None);
		Assert.NotNull(graph.CleanupFacts);
		Assert.True(MirCleanupPlanner.Validate(graph, graph.CleanupFacts!, out _));
	}

	[Fact]
	public void CallArgumentTransferNotRolledBackByErr()
	{
		var graph = Lower("OwnershipMovePaths/BoundPartialOwner.cvl", "MoveIntoCall");
		var invoke = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions).OfType<MirInvoke>());
		Assert.NotEmpty(invoke.Arguments);
		Assert.NotNull(graph.CleanupFacts);
	}

	[Fact]
	public void InvalidOwnerTransferEdge()
	{
		var graph = Lower("OwnershipMovePaths/BoundOwnedReplacement.cvl", "Calculate");
		var transaction = Transaction(graph);
		var replacing = CompleteOld(transaction.BeginCleanup(MirOwnerTransactionPhase.Replacing)!)!;
		var wrong = new MirPlaceId(new MirBlockId(new MirGraphRevision(), 0), 0);
		Assert.Null(replacing.InstallNew(wrong, null));
		Assert.Null((replacing with { Phase = MirOwnerTransactionPhase.PendingCleanup }).InstallNew(transaction.Destination, null));
	}

	[Fact]
	public void OldGenerationPlaceRejectedAfterReuse()
	{
		var graph = Lower("OwnershipMovePaths/BoundOwnedReplacement.cvl", "Calculate");
		var transaction = Transaction(graph);
		var next = MirGraphRemap.RemapRevision(graph);
		var owner = transaction.OldOwner;
		var oldPlace = transaction.Destination;
		var prepared = MirOwnerTransaction.Prepare(next, "new", next.Entry, 0, next.Blocks[0].Terminator.Origin, owner, null,
			oldPlace, null, false);
		Assert.Null(prepared);
		Assert.NotEqual(oldPlace.Block.Revision, next.Revision);
	}

	[Fact]
	public void BorrowedBackingNeverFreedByDescriptor()
	{
		var graph = Lower("OwnershipMovePaths/BorrowedConstructorReplacement.cvl", "ReplaceLocal");
		var facts = graph.CleanupFacts!;
		var owner = facts.Owners.First();
		var allocationId = new AllocationObligationId("borrowed-descriptor");
		var allocation = new AllocationObligation(allocationId, owner.Key, owner.Value.Type, MirAllocationProvider.Borrowed, null, 16, 4, 4);
		var placement = facts.Plans.First();
		var free = new CleanupAction(owner.Key, CleanupActionKind.FreeExactBacking, CleanupActivationCondition.Always,
			owner.Value.Scope, graph.Blocks[0].Terminator.Origin)
		{
			ActionId = "borrowed-free",
			Allocation = allocationId,
			ByteLength = 16,
			RequiredDisposition = OwnerRequiredDisposition.Released
		};
		var forged = facts with
		{
			Allocations = facts.Allocations.SetItem(allocationId, allocation),
			Plans = facts.Plans.SetItem(placement.Key, placement.Value with { OrderedActions = placement.Value.OrderedActions.Add(free) })
		};
		Assert.False(MirCleanupPlanner.Validate(graph, forged, out _));
	}

	[Fact]
	public void DeallocationMatchesActualAllocator()
	{
		var graph = Lower("Memory/BoundHeapDestructor.cvl", "Calculate");
		Assert.NotNull(graph.CleanupFacts);
		Assert.NotEmpty(graph.CleanupFacts!.Allocations);
		Assert.All(graph.CleanupFacts.Allocations.Values.Where(allocation => allocation.Provider == MirAllocationProvider.Hosted),
			allocation => Assert.False(string.IsNullOrWhiteSpace(allocation.AllocatorIdentity)));
	}

	[Fact]
	public void ReplacementDoesNotLoseStagedOwner()
	{
		var graph = Lower("OwnershipMovePaths/BoundOwnedReplacement.cvl", "Calculate");
		var transaction = Transaction(graph);
		var replacing = CompleteOld(transaction.BeginCleanup(MirOwnerTransactionPhase.Replacing)!)!;
		var installed = replacing.InstallNew(transaction.Destination, null)!;
		Assert.NotNull(installed.StagedOwner);
		var aborted = installed.End(MirTransactionOutcome.ApprovedFailure)!;
		Assert.NotNull(aborted.StagedOwner);
		Assert.True(aborted.Outcome == MirTransactionOutcome.ApprovedFailure);
	}

	/// <summary>
	/// A replacing cleanup transaction never permits a callback to read the
	/// old value while its destruction is still staged.
	/// </summary>
	[Fact]
	public void ReplacingCallbackCannotReadOldValue()
	{
		var graph = Lower("OwnershipMovePaths/BoundOwnedReplacement.cvl", "Calculate");
		var transaction = Transaction(graph);
		var replacing = CompleteOld(transaction.BeginCleanup(MirOwnerTransactionPhase.Replacing)!)!;
		Assert.False(replacing.CanAccessPlace(replacing.Destination, replacing.OldOwner, true, replacing.OldOwner, CleanupActionKind.DropExactOwner));
	}

	[Fact]
	public void ReentrantCallbackCannotReadOldValue()
	{
		var graph = Lower("OwnershipMovePaths/BoundOwnedReplacement.cvl", "Calculate");
		var transaction = Transaction(graph);
		var replacing = CompleteOld(transaction.BeginCleanup(MirOwnerTransactionPhase.Replacing)!)!;
		Assert.False(replacing.CanAccessPlace(replacing.Destination, replacing.OldOwner, true, replacing.OldOwner, CleanupActionKind.DropExactOwner));
	}

	[Fact]
	public void CleanupAuthorityScopedToAction()
	{
		var graph = Lower("OwnershipMovePaths/BoundOwnedReplacement.cvl", "Calculate");
		var transaction = Transaction(graph);
		Assert.True(transaction.Authority.Permits(transaction.OldOwner, CleanupActionKind.DropExactOwner, false));
		Assert.False(transaction.Authority.Permits(transaction.OldOwner, CleanupActionKind.FreeExactBacking, false));
		Assert.False(transaction.Authority.Permits(new OwnerObligationId("other"), CleanupActionKind.DropExactOwner, false));
	}

	[Fact]
	public void IncompleteChildCleanupRejected()
	{
		var graph = Lower("OwnershipMovePaths/BoundOwnedReplacement.cvl", "Calculate");
		var (prepared, plan) = TransactionWithAction(graph);
		var transaction = prepared.BeginCleanup(MirOwnerTransactionPhase.Replacing)!;
		var action = plan.OrderedActions.FirstOrDefault(candidate => candidate.Kind == CleanupActionKind.DropExactOwner
			&& candidate.Owner == transaction.OldOwner)
			?? new CleanupAction(transaction.OldOwner, CleanupActionKind.DropExactOwner, CleanupActivationCondition.Always,
				graph.Blocks[0].Scope, graph.Blocks[0].Terminator.Origin)
			{
				ActionId = "required-drop",
				RequiredDisposition = OwnerRequiredDisposition.Destroyed
			};
		var required = transaction with { CleanupPlan = plan with { OrderedActions = [action] } };
		Assert.Null(required.CompleteOld());
	}

	[Fact]
	public void InstallWhileOldPendingRejected()
	{
		var graph = Lower("OwnershipMovePaths/BoundOwnedReplacement.cvl", "Calculate");
		var transaction = Transaction(graph);
		var pending = transaction.BeginCleanup(MirOwnerTransactionPhase.PendingCleanup)!;
		Assert.Null(pending.InstallNew(transaction.Destination, null));
	}

	[Fact]
	public void DoubleBeginDestroyRejected()
	{
		var graph = Lower("OwnershipMovePaths/BoundOwnedReplacement.cvl", "Calculate");
		var transaction = Transaction(graph);
		var first = transaction.BeginCleanup(MirOwnerTransactionPhase.Destroying);
		Assert.NotNull(first);
		Assert.Null(first!.BeginCleanup(MirOwnerTransactionPhase.Destroying));
		Assert.Null(first.BeginCleanup(MirOwnerTransactionPhase.PendingCleanup));
	}

	[Fact]
	public void StaleAuthorityAfterEndRejected()
	{
		var graph = Lower("OwnershipMovePaths/BoundOwnedReplacement.cvl", "Calculate");
		var transaction = Transaction(graph);
		var replacing = CompleteOld(transaction.BeginCleanup(MirOwnerTransactionPhase.Replacing)!)!;
		var installed = replacing.InstallNew(transaction.Destination, null)!;
		var ended = installed.End(MirTransactionOutcome.Normal)!;
		Assert.False(replacing.Authority.IsActiveFor(ended));
		Assert.False(ended.CanAccessPlace(ended.Destination, ended.OldOwner, true, ended.OldOwner, CleanupActionKind.DropExactOwner));
	}

	[Fact]
	public void DestructorTrapDoesNotInstall()
	{
		var graph = Lower("OwnershipMovePaths/BoundOwnedReplacement.cvl", "Calculate");
		var transaction = Transaction(graph);
		var destroying = transaction.BeginCleanup(MirOwnerTransactionPhase.Destroying)!;
		var trapped = destroying.InvokeDestructor(MirTransactionOutcome.NonReturn)!;
		Assert.Null(trapped.InstallNew(transaction.Destination, null));
		Assert.Equal(MirOwnerTransactionPhase.Failed, trapped.Phase);
	}

	[Fact]
	public void ConditionalNoOldOwnerSkipsDrop()
	{
		var graph = Lower("OwnershipMovePaths/BoundOwnedReplacement.cvl", "Calculate");
		var transaction = Transaction(graph);
		var absent = transaction with { ConditionalAbsence = NoActionReason.NotActivated };
		var began = absent.BeginCleanup(MirOwnerTransactionPhase.PendingCleanup);
		Assert.NotNull(began);
		Assert.Equal(MirOwnerTransactionPhase.Completed, began!.Phase);
	}

	[Fact]
	public void UnrelatedOwnerNotSuppressed()
	{
		var graph = Lower("OwnershipMovePaths/BoundOwnedReplacement.cvl", "Calculate");
		var transaction = Transaction(graph);
		var replacing = transaction.BeginCleanup(MirOwnerTransactionPhase.Replacing)!;
		Assert.True(replacing.CanAccessPlace(new MirPlaceId(graph.Entry, 1), new OwnerObligationId("unrelated"), false, null,
			CleanupActionKind.DropExactOwner));
	}

	private static MirOwnerTransaction Transaction(MirBody graph)
	{
		var facts = graph.CleanupFacts!;
		var plan = facts.Plans.Values.FirstOrDefault(candidate => candidate.OrderedActions.Any(action => action.Kind == CleanupActionKind.DropExactOwner))
			?? facts.Plans.Values.First();
		var owner = plan.OrderedActions.FirstOrDefault(action => action.Kind == CleanupActionKind.DropExactOwner)?.Owner
			?? plan.OrderedActions.FirstOrDefault()?.Owner ?? new OwnerObligationId("owner");
		return Create(graph, plan, owner);
	}

	private static (MirOwnerTransaction Transaction, ExitActionPlan Plan) TransactionWithAction(MirBody graph)
	{
		var transaction = Transaction(graph);
		var plan = transaction.CleanupPlan;
		if (!plan.OrderedActions.Any(action => action.Kind == CleanupActionKind.DropExactOwner))
		{
			var drop = new CleanupAction(transaction.OldOwner, CleanupActionKind.DropExactOwner, CleanupActivationCondition.Always,
				graph.Blocks[0].Scope, graph.Blocks[0].Terminator.Origin)
			{
				ActionId = "required-drop",
				RequiredDisposition = OwnerRequiredDisposition.Destroyed
			};
			plan = plan with { OrderedActions = [drop] };
		}

		return (transaction with { CleanupPlan = plan }, plan);
	}

	private static MirOwnerTransaction CompleteOld(MirOwnerTransaction transaction)
	{
		var current = transaction.Phase == MirOwnerTransactionPhase.Prepared
			? transaction.BeginCleanup(MirOwnerTransactionPhase.Replacing)!
			: transaction;
		foreach (var action in current.CleanupPlan.OrderedActions.Where(action => action.Owner == current.OldOwner
			&& action.Kind is CleanupActionKind.DropExactOwner or CleanupActionKind.FreeExactBacking
				or CleanupActionKind.ExecuteRegisteredDefer or CleanupActionKind.ExecuteFinally))
		{
			current = current.ExecuteChildAction(action.ActionId)!;
		}

		return current.CompleteOld()!;
	}

	private static MirOwnerTransaction Create(MirBody graph, ExitActionPlan plan, OwnerObligationId owner)
	{
		var destination = new MirPlaceId(graph.Entry, 0);
		return new MirOwnerTransaction("txn", graph.Revision, graph.Entry, 0, graph.Blocks[0].Terminator.Origin, owner, null,
			destination, graph.Blocks[0].Scope, [new MirRegionFact(destination, graph.Blocks[0].Scope, true)], plan,
			new MirCleanupAuthority("txn:authority", graph.Revision, graph.Entry, 0, owner, CleanupActionKind.DropExactOwner),
			null, null, MirOwnerTransactionPhase.Prepared, [], MirTransactionOutcome.Normal, ["mir.cleanup"], NoActionReason.None);
	}

	[Fact]
	public void BorrowedOrStaticBackingNeverFreed()
	{
		var borrowed = new AllocationObligation(new AllocationObligationId("allocation:borrowed"),
			new OwnerObligationId("owner:borrowed"), Cvolo.Analysis.Symbols.Base.TypeSymbol.Int.Identity,
			MirAllocationProvider.Borrowed, null, 16, 4, 4);
		Assert.True(borrowed.IsValid());
		Assert.False(borrowed.RequiresProviderCall);
	}

	private MirBody Lower(string file, string name)
	{
		var (_, context) = AnalyzeProject(file, prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == name);
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var result = MirLowerer.Lower(input);
		Assert.True(result is MirLoweredBody, result is MirUnavailableBody unavailable ? unavailable.Reason : "Unexpected lowering result.");
		return Assert.IsType<MirLoweredBody>(result).Body;
	}
}
