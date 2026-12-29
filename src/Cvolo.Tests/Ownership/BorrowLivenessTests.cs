using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Ownership.Liveness;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Tests.Ownership;

public sealed class BorrowLivenessTests
{
	private static BorrowLivenessBlock Block(int id, params BorrowLivenessOperation[] operations)
	{
		return new BorrowLivenessBlock(id, operations.ToImmutableArray(), ImmutableArray<RetentionNode>.Empty);
	}

	private static BorrowLivenessProgram Program(int entry, IEnumerable<(int Source, int Target)> edges,
		params BorrowLivenessBlock[] blocks)
	{
		return new BorrowLivenessProgram(blocks.ToImmutableArray(), edges.ToImmutableArray(), entry);
	}

	/// <summary>A receiver use keeps the borrow demanded before the final call.</summary>
	[Fact]
	public void BorrowLastUseReceiver()
	{
		var handle = RetentionNode.Borrow(0);
		var program = Program(0, [], Block(0, BorrowLivenessOperation.Use(handle, receiver: true)));

		var result = BorrowLiveness.Analyze(program, RetentionGraph.Empty, cancellationToken: TestContext.Current.CancellationToken);

		Assert.True(result.IsLiveBefore(0, handle));
		Assert.False(result.IsLiveAfter(0, handle));
		Assert.True(result.CanExpire(handle, 0));
	}

	/// <summary>An outer borrow is live through an inner block that uses it.</summary>
	[Fact]
	public void BorrowInnerBlock()
	{
		var handle = RetentionNode.Borrow(0);
		var program = Program(0, [(0, 1)],
			Block(0),
			Block(1, BorrowLivenessOperation.Use(handle)));

		var result = BorrowLiveness.Analyze(program, RetentionGraph.Empty, cancellationToken: TestContext.Current.CancellationToken);

		Assert.True(result.IsLiveAfter(0, handle));
		Assert.False(result.CanExpire(handle, 0));
		Assert.True(result.IsLiveBefore(1, handle));
	}

	/// <summary>Branch joins and loop backedges union possible future uses.</summary>
	[Fact]
	public void BorrowJoinAndBackedge()
	{
		var handle = RetentionNode.Borrow(0);
		var program = Program(0, [(0, 1), (0, 2), (1, 0)],
			Block(0),
			Block(1, BorrowLivenessOperation.Use(handle)),
			Block(2));

		var result = BorrowLiveness.Analyze(program, RetentionGraph.Empty, cancellationToken: TestContext.Current.CancellationToken);

		Assert.True(result.IsLiveAfter(0, handle));
		Assert.True(result.IsLiveBefore(1, handle));
		Assert.Contains(2, result.Reachability);
		Assert.False(result.IsLiveAfter(2, handle));
	}

	/// <summary>An unknown call effect keeps possible handles conservatively live.</summary>
	[Fact]
	public void BorrowUnknownCallEffect()
	{
		var handle = RetentionNode.Borrow(0);
		var program = Program(0, [], Block(0,
			BorrowLivenessOperation.UnknownEffect([handle])));

		var result = BorrowLiveness.Analyze(program, RetentionGraph.Empty, cancellationToken: TestContext.Current.CancellationToken);

		Assert.True(result.IsLiveBefore(0, handle));
		Assert.Contains(handle, result.RequiredAt(0, 0, RetentionGraph.Empty));
	}

	/// <summary>Uses inside a reachable non-returning loop remain live at entry.</summary>
	[Fact]
	public void BorrowUseInInfiniteScc()
	{
		var handle = RetentionNode.Borrow(0);
		var program = Program(0, [(0, 1), (1, 0)],
			Block(0),
			Block(1, BorrowLivenessOperation.Use(handle)));

		var result = BorrowLiveness.Analyze(program, RetentionGraph.Empty, cancellationToken: TestContext.Current.CancellationToken);

		Assert.True(result.IsLiveBefore(0, handle));
		Assert.True(result.IsLiveAfter(0, handle));
		Assert.Contains(1, result.Reachability);
	}

	/// <summary>A reachable loop without uses still converges to empty liveness.</summary>
	[Fact]
	public void NoUseInfiniteScc()
	{
		var handle = RetentionNode.Borrow(0);
		var program = Program(0, [(0, 1), (1, 0)],
			Block(0),
			Block(1));

		var result = BorrowLiveness.Analyze(program, RetentionGraph.Empty, cancellationToken: TestContext.Current.CancellationToken);

		Assert.Contains(0, result.Reachability);
		Assert.Contains(1, result.Reachability);
		Assert.False(result.IsLiveBefore(0, handle));
		Assert.False(result.IsLiveAfter(1, handle));
	}

	/// <summary>A weak kill never removes a possible live alias handle.</summary>
	[Fact]
	public void WeakKillPreservesPossibleAlias()
	{
		var handle = RetentionNode.Borrow(0);
		var program = Program(0, [(0, 1)],
			Block(0, BorrowLivenessOperation.WeakKillHandle(handle)),
			Block(1, BorrowLivenessOperation.Use(handle)));

		var result = BorrowLiveness.Analyze(program, RetentionGraph.Empty, cancellationToken: TestContext.Current.CancellationToken);

		Assert.True(result.IsLiveBefore(0, handle));
		Assert.True(result.IsLiveAfter(0, handle));
	}

	/// <summary>Two live delegates retain independent alias dependencies.</summary>
	[Fact]
	public void DelegateAliasLiveness()
	{
		var first = RetentionNode.Value(0);
		var second = RetentionNode.Value(1);
		var backing = RetentionNode.Backing(0);
		var graph = RetentionGraph.Empty
			.MarkValidRoot(backing)
			.Bind(backing, ProvenanceFact.Static)
			.Bind(first, ProvenanceFact.FromDependencies([backing]))
			.Bind(second, ProvenanceFact.FromDependencies([backing]));
		var program = Program(0, [], Block(0, BorrowLivenessOperation.Use(second)));

		var result = BorrowLiveness.Analyze(program, graph, cancellationToken: TestContext.Current.CancellationToken);

		Assert.Contains(second, result.LiveBefore(0));
		Assert.DoesNotContain(first, result.LiveBefore(0));
		Assert.Contains(backing, result.RequiredAtBlockExit(0));
	}

	/// <summary>A delegate may expire only after the final alias continuation.</summary>
	[Fact]
	public void DelegateFinalAliasExpiry()
	{
		var handle = RetentionNode.Value(0);
		var program = Program(0, [(0, 1), (1, 2)],
			Block(0),
			Block(1, BorrowLivenessOperation.Use(handle)),
			Block(2));

		var result = BorrowLiveness.Analyze(program, RetentionGraph.Empty, cancellationToken: TestContext.Current.CancellationToken);

		Assert.False(result.CanExpire(handle, 0));
		Assert.True(result.CanExpire(handle, 1));
		Assert.False(result.IsLiveAfter(1, handle));
		Assert.True(result.CanExpire(handle, 2));
	}

	/// <summary>Nested closure contexts propagate the owning environment dependency.</summary>
	[Fact]
	public void NestedDelegateContextRetention()
	{
		var context = RetentionNode.Context(0);
		var backing = RetentionNode.Backing(1);
		var graph = RetentionGraph.Empty
			.MarkValidRoot(backing)
			.Bind(backing, ProvenanceFact.Static)
			.Bind(context, ProvenanceFact.FromDependencies([backing]));

		Assert.Contains(backing, graph.RequiredClosure([context]));
		var invalidated = graph.Invalidate([backing]);
		Assert.True(invalidated.IsExpired(context));
	}

	/// <summary>A receiver-only use is still demanded before the call.</summary>
	[Fact]
	public void ReceiverOnlyUseDoesNotReleaseBorrowBeforeTheCall()
	{
		var handle = RetentionNode.Borrow(1);
		var program = Program(0, [], Block(0, BorrowLivenessOperation.Use(handle, receiver: true)));

		var result = BorrowLiveness.Analyze(program, RetentionGraph.Empty, cancellationToken: TestContext.Current.CancellationToken);

		Assert.Contains(handle, result.RequiredAt(0, 0, RetentionGraph.Empty));
		Assert.Contains(handle, result.LiveBefore(0));
	}

	/// <summary>An inner block scan cannot release an outer reference used later.</summary>
	[Fact]
	public void EnclosingReferenceIsNotReleasedByAnInnerBlockScan()
	{
		var handle = RetentionNode.Borrow(2);
		var program = Program(0, [(0, 1), (1, 2)],
			Block(0),
			Block(1),
			Block(2, BorrowLivenessOperation.Use(handle)));

		var result = BorrowLiveness.Analyze(program, RetentionGraph.Empty, cancellationToken: TestContext.Current.CancellationToken);

		Assert.False(result.CanExpire(handle, 1));
		Assert.True(result.IsLiveAfter(1, handle));
		Assert.Contains(handle, result.RequiredAt(1, 0, RetentionGraph.Empty));
	}

	/// <summary>Nested expressions and multiple successors keep the reference demanded.</summary>
	[Fact]
	public void NestedExpressionVariantsDoNotSilentlyHideReferenceUse()
	{
		var handle = RetentionNode.Borrow(3);
		var program = Program(0, [(0, 1), (0, 2)],
			Block(0),
			Block(1, BorrowLivenessOperation.Use(handle, cleanup: true)),
			Block(2, BorrowLivenessOperation.Use(handle, capture: true)));

		var result = BorrowLiveness.Analyze(program, RetentionGraph.Empty, cancellationToken: TestContext.Current.CancellationToken);

		Assert.True(result.IsLiveAfter(0, handle));
		Assert.False(result.CanExpire(handle, 0));
	}

	/// <summary>Protected outer handles block expiry even without local future uses.</summary>
	[Fact]
	public void ProtectedOuterReferenceSurvivesInnerBlockAndBackedge()
	{
		var handle = RetentionNode.Borrow(4);
		var program = Program(0, [(0, 1), (1, 0), (1, 2)],
			Block(0),
			Block(1),
			Block(2));

		var result = BorrowLiveness.Analyze(program, RetentionGraph.Empty, cancellationToken: TestContext.Current.CancellationToken);

		Assert.Contains(0, result.Reachability);
		Assert.False(result.CanExpire(handle, 2, [handle]));
		Assert.True(result.CanExpire(handle, 2));
	}

	/// <summary>Unreachable blocks publish no facts rather than empty live state.</summary>
	[Fact]
	public void UnreachableBlockPublishesNoFacts()
	{
		var handle = RetentionNode.Borrow(5);
		var program = Program(0, [(0, 1), (2, 3)],
			Block(0),
			Block(1, BorrowLivenessOperation.Use(handle)),
			Block(2),
			Block(3, BorrowLivenessOperation.Use(handle)));

		var result = BorrowLiveness.Analyze(program, RetentionGraph.Empty, cancellationToken: TestContext.Current.CancellationToken);

		Assert.DoesNotContain(2, result.Reachability);
		Assert.DoesNotContain(3, result.Reachability);
		Assert.DoesNotContain(2, result.Result.InStates.Keys);
		Assert.False(result.CanExpire(handle, 3));
	}

	/// <summary>A stale graph revision cannot supply liveness facts.</summary>
	[Fact]
	public void StaleGraphRevisionRejected()
	{
		var handle = RetentionNode.Borrow(6);
		var program = Program(0, [], Block(0, BorrowLivenessOperation.Use(handle)));
		var result = BorrowLiveness.Analyze(program, RetentionGraph.Empty, cancellationToken: TestContext.Current.CancellationToken);

		Assert.True(result.Result.Matches(result.GraphRevision, result.Result.BodyInstance, result.PolicyRevision));
		Assert.False(result.Result.Matches(new object(), result.Result.BodyInstance, result.PolicyRevision));
	}

	/// <summary>Borrow capability conflicts use place relationships rather than names.</summary>
	[Fact]
	public void BorrowConflictReportsPolicySeparatelyFromValidity()
	{
		var revision = new HirBodyRevision();
		var target = PlaceKey.Local(new HirLocalId(revision, 0), TypeSymbol.Int.Identity);
		var loan = new ActiveLoan(default, target, BorrowCapabilityKind.ReadOnly, false, RetentionNode.Borrow(0),
			ImmutableHashSet<RetentionNode>.Empty);

		Assert.Equal(BorrowCapabilityVerdict.RejectedMandatoryValidity,
			BorrowCapabilityRules.Evaluate(AccessCapability.Write, target, BorrowCapabilityKind.Mutable,
				MandatoryValidity.Unproven, [loan], false, false));
		Assert.Equal(BorrowCapabilityVerdict.RejectedPolicyConflict,
			BorrowCapabilityRules.Evaluate(AccessCapability.Write, target, BorrowCapabilityKind.Mutable,
				MandatoryValidity.Proven, [loan], false, false));
	}
}
