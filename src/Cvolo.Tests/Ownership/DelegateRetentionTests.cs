using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Ownership.Liveness;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Tests.Ownership;

public sealed class DelegateRetentionTests
{
	private static TypeIdentity Nominal => TypeSymbol.Int.Identity;

	/// <summary>
	/// Default capture copies a snapshot and leaves the source owner live.
	/// </summary>
	[Fact]
	public void DelegateSnapshotCopy()
	{
		var effect = DelegateRetentionRules.CaptureEffect(DelegateCaptureMode.Default, false, true);
		Assert.True(effect.CopiesSnapshot);
		Assert.True(effect.CopiesSource);
		Assert.False(effect.MovesOwner);
		Assert.False(effect.OwnsCapture);
		Assert.False(effect.BorrowsReadonly);
	}

	/// <summary>
	/// Move capture transfers owning resource responsibility to the environment once.
	/// </summary>
	[Fact]
	public void DelegateMoveCapture()
	{
		var effect = DelegateRetentionRules.CaptureEffect(DelegateCaptureMode.Move, true, false);
		Assert.True(effect.MovesOwner);
		Assert.True(effect.OwnsCapture);
		Assert.True(effect.TransfersResource);
		Assert.False(effect.CopiesSnapshot);
	}

	/// <summary>
	/// A moved capture is consumed from the source and destroyed once in the environment.
	/// </summary>
	[Fact]
	public void DelegateMovedCaptureConsumption()
	{
		var capture = RetentionNode.Local(new HirLocalId(new HirBodyRevision(), 0));
		var environment = DelegateEnvironmentFact.Create(RetentionNode.Context(1), RetentionNode.Context(2), [capture]);
		var cleanup = environment.CleanupAtScope(RetentionNode.Context(2), activeOnPath: true);
		Assert.True(DelegateRetentionRules.OwnsMovedCaptureExactlyOnce(environment, cleanup));
		Assert.Equal([capture], cleanup.DestroyedOwnedCaptures);
	}

	/// <summary>
	/// Reference capture borrows readonly and never destroys its referent.
	/// </summary>
	[Fact]
	public void DelegateRefCapture()
	{
		var effect = DelegateRetentionRules.CaptureEffect(DelegateCaptureMode.Ref, true, false);
		Assert.True(effect.BorrowsReadonly);
		Assert.False(effect.OwnsCapture);
		Assert.False(effect.DestroysReferent);
		Assert.Equal(DelegateCaptureVerdict.Allowed,
			DelegateRetentionRules.InspectCapture(DelegateCaptureMode.Ref, false, false, true));
	}

	/// <summary>
	/// Copied delegates retain the shared backing dependency.
	/// </summary>
	[Fact]
	public void DelegateAliasLiveness()
	{
		var backing = RetentionNode.Backing(0);
		var first = DelegateValueFact.ScopedEnvironment(Nominal, RetentionNode.Context(0), [backing]);
		var copy = first.Join(first);
		Assert.Equal(DelegateContextKind.ScopedEnvironment, copy.Context);
		Assert.NotNull(copy.Environment);
		Assert.Equal(DelegateStoreVerdict.RejectedEnvironmentContext,
			DelegateRetentionRules.ValidateStore(true, copy));
	}

	/// <summary>
	/// A delegate expires only when no live alias or dependency remains.
	/// </summary>
	[Fact]
	public void DelegateFinalAliasExpiry()
	{
		var handle = RetentionNode.Value(0);
		var graph = RetentionGraph.Empty
			.MarkValidRoot(handle)
			.Bind(handle, ProvenanceFact.Static);
		Assert.True(graph.Validate(handle));
		Assert.False(graph.Invalidate([handle]).Validate(handle));
	}

	/// <summary>
	/// Nested delegate capture retains the hidden outer context dependency.
	/// </summary>
	[Fact]
	public void DelegateNestedCapture()
	{
		var outer = RetentionNode.Context(0);
		var inner = RetentionNode.Context(1);
		var graph = RetentionGraph.Empty
			.MarkValidRoot(outer)
			.Bind(outer, ProvenanceFact.Static)
			.Bind(inner, ProvenanceFact.FromDependencies([outer]));
		Assert.Contains(outer, graph.RequiredClosure([inner]));
		Assert.False(graph.Invalidate([outer]).Validate(inner));
	}

	/// <summary>
	/// A receiver borrow preserves receiver context and cannot escape as static.
	/// </summary>
	[Fact]
	public void DelegateReceiverBorrow()
	{
		var fact = DelegateValueFact.ReceiverBorrow(Nominal, RetentionNode.Receiver(0));
		Assert.Equal(DelegateContextKind.ReceiverBorrow, fact.Context);
		Assert.Equal(DelegateEscapeVerdict.RejectedReceiver, DelegateRetentionRules.ValidateEscape(fact));
		Assert.Equal(DelegateCaptureVerdict.Allowed,
			DelegateRetentionRules.InspectReceiver(false, false));
	}

	/// <summary>
	/// Direct ref/refvar lexical capture is rejected in every mode.
	/// </summary>
	[Fact]
	public void DelegateDirectBorrowedBindingCapture()
	{
		Assert.Equal(DelegateCaptureVerdict.RejectedDirectReferenceBinding,
			DelegateRetentionRules.InspectCapture(DelegateCaptureMode.Default, true, false, false));
		Assert.Equal(DelegateCaptureVerdict.RejectedDirectReferenceBinding,
			DelegateRetentionRules.InspectCapture(DelegateCaptureMode.Move, true, false, false));
		Assert.Equal(DelegateCaptureVerdict.RejectedDirectReferenceBinding,
			DelegateRetentionRules.InspectCapture(DelegateCaptureMode.Ref, true, false, false));
	}

	/// <summary>
	/// A mutable capability-bearing source is rejected in all capture modes.
	/// </summary>
	[Fact]
	public void DelegateMutableCapabilityCapture()
	{
		Assert.Equal(DelegateCaptureVerdict.RejectedMutableCapability,
			DelegateRetentionRules.InspectCapture(DelegateCaptureMode.Default, false, true, false));
		Assert.Equal(DelegateCaptureVerdict.RejectedMutableCapability,
			DelegateRetentionRules.InspectCapture(DelegateCaptureMode.Move, false, true, false));
	}

	/// <summary>
	/// A readonly-provenance aggregate may be captured without transfer.
	/// </summary>
	[Fact]
	public void DelegateReadonlyAggregateCapture()
	{
		Assert.Equal(DelegateCaptureVerdict.Allowed,
			DelegateRetentionRules.InspectCapture(DelegateCaptureMode.Default, false, false, false));
		Assert.False(DelegateRetentionRules.ContainsMutableBorrowCapability(TypeSymbol.Int));
	}

	/// <summary>
	/// Lexical owner cleanup destroys moved captures once and releases borrow aliases.
	/// </summary>
	[Fact]
	public void DelegateLexicalEnvironmentCleanup()
	{
		var owned = RetentionNode.Local(new HirLocalId(new HirBodyRevision(), 0));
		var borrowed = RetentionNode.Backing(1);
		var scope = RetentionNode.Context(2);
		var environment = DelegateEnvironmentFact.Create(RetentionNode.Context(3), scope, [owned], [borrowed]);
		var cleanup = environment.CleanupAtScope(scope, activeOnPath: true);

		Assert.True(cleanup.DestroysEnvironment);
		Assert.Equal([owned], cleanup.DestroyedOwnedCaptures);
		Assert.Contains(borrowed, cleanup.ReleasedBorrowDependencies);
	}

	/// <summary>
	/// An argument lambda environment stays alive through the call and owner cleanup.
	/// </summary>
	[Fact]
	public void DelegateArgumentEnvironment()
	{
		var scope = RetentionNode.Context(0);
		var environment = DelegateEnvironmentFact.Create(RetentionNode.Context(1), scope);
		Assert.True(environment.Active);
		Assert.True(environment.CleanupAtOwnerScope);
		Assert.True(environment.CleanupAtScope(scope, activeOnPath: true).DestroysEnvironment);
	}

	/// <summary>
	/// Conditional formation retains both active and absent alternatives.
	/// </summary>
	[Fact]
	public void DelegateConditionalFormation()
	{
		var scope = RetentionNode.Context(0);
		var active = DelegateEnvironmentFact.Create(RetentionNode.Context(1), scope);
		var absent = active with { Active = false, MaybeActive = false };
		var joined = active.Join(absent);
		Assert.False(joined.Active);
		Assert.True(joined.MaybeActive);
		Assert.False(joined.CleanupAtScope(scope, activeOnPath: false).DestroysEnvironment);
	}

	/// <summary>
	/// Loop formation may create multiple runtime environment instances.
	/// </summary>
	[Fact]
	public void DelegateLoopEnvironment()
	{
		var scope = RetentionNode.Context(0);
		var first = DelegateEnvironmentFact.Create(RetentionNode.Context(1), scope);
		var second = first with { Active = false, MaybeActive = true };
		var joined = first.Join(second);
		Assert.True(joined.MaybeActive);
		Assert.Equal(scope, joined.OwnerScope);
	}

	/// <summary>
	/// Environment cleanup cannot move outside its lexical owner block.
	/// </summary>
	[Fact]
	public void DelegateEscapesOwnerBlock()
	{
		var owner = RetentionNode.Context(0);
		var external = RetentionNode.Context(9);
		var environment = DelegateEnvironmentFact.Create(RetentionNode.Context(1), owner);
		Assert.False(environment.CleanupAtScope(external, activeOnPath: true).DestroysEnvironment);
	}

	/// <summary>
	/// Returning a parameter-derived delegate is rejected.
	/// </summary>
	[Fact]
	public void DelegateParameterReturn()
	{
		var fact = DelegateValueFact.FromParameter(Nominal, [RetentionNode.Parameter(0)]);
		Assert.False(DelegateRetentionRules.ValidateBoundaryUse(fact, DelegateBoundaryUse.ReturnDirect));
		Assert.Equal(DelegateEscapeVerdict.RejectedParameterDerived, DelegateRetentionRules.ValidateEscape(fact));
	}

	/// <summary>
	/// Parameter-derived marker survives projection through references.
	/// </summary>
	[Fact]
	public void DelegateReferenceParameterExposure()
	{
		var fact = DelegateValueFact.FromParameter(Nominal, [RetentionNode.Parameter(0)]);
		var projected = fact.Project(Nominal);
		Assert.True(projected.ParameterDerived);
		Assert.Equal(DelegateBoundaryUse.ReturnAggregate,
			DelegateBoundaryUse.ReturnAggregate);
		Assert.False(DelegateRetentionRules.ValidateBoundaryUse(projected, DelegateBoundaryUse.ReturnAggregate));
	}

	/// <summary>
	/// Parameter-derived marker survives view, slice and optional projections.
	/// </summary>
	[Fact]
	public void DelegateViewParameterExposure()
	{
		var fact = DelegateValueFact.FromParameter(Nominal, [RetentionNode.Parameter(0)]);
		var projected = fact.Project(Nominal, 1);
		Assert.True(projected.ParameterDerived);
		Assert.Equal(DelegateStoreVerdict.RejectedParameterDerived,
			DelegateRetentionRules.ValidateStore(true, projected));
	}

	/// <summary>
	/// Forwarding a parameter-derived delegate to a compatible parameter is allowed.
	/// </summary>
	[Fact]
	public void DelegateLocalForwarding()
	{
		var fact = DelegateValueFact.FromParameter(Nominal, [RetentionNode.Parameter(0)]);
		Assert.True(DelegateRetentionRules.ValidateBoundaryUse(fact, DelegateBoundaryUse.Invoke));
		Assert.True(DelegateRetentionRules.ValidateBoundaryUse(fact, DelegateBoundaryUse.CopyLocal));
		Assert.True(DelegateRetentionRules.ValidateBoundaryUse(fact, DelegateBoundaryUse.ForwardNonEscaping));
		Assert.False(DelegateRetentionRules.ValidateBoundaryUse(fact, DelegateBoundaryUse.StoreLongLived));
	}

	/// <summary>
	/// An escaping refvar store rejects capturing environments.
	/// </summary>
	[Fact]
	public void DelegateEscapingRefvarStore()
	{
		var fact = DelegateValueFact.ScopedEnvironment(Nominal, RetentionNode.Context(0));
		Assert.Equal(DelegateStoreVerdict.RejectedEnvironmentContext,
			DelegateRetentionRules.ValidateStore(true, fact));
	}

	/// <summary>
	/// A static delegate may be stored in an escaping destination.
	/// </summary>
	[Fact]
	public void DelegateStaticRefvarStore()
	{
		var fact = DelegateValueFact.Static(Nominal);
		Assert.Equal(DelegateStoreVerdict.Allowed,
			DelegateRetentionRules.ValidateStore(true, fact));
		Assert.Equal(DelegateStoreVerdict.Allowed,
			DelegateRetentionRules.ValidateStore(false, fact));
	}

	/// <summary>
	/// A parameter-derived marker survives projected stores.
	/// </summary>
	[Fact]
	public void DelegateEscapingProjectedStore()
	{
		var fact = DelegateValueFact.FromParameter(Nominal, [RetentionNode.Parameter(0)]).Project(Nominal);
		Assert.Equal(DelegateStoreVerdict.RejectedParameterDerived,
			DelegateRetentionRules.ValidateStore(true, fact));
	}

	/// <summary>
	/// A mixed aggregate delegate store is rejected as a whole.
	/// </summary>
	[Fact]
	public void DelegateEscapingAggregateStore()
	{
		Assert.Equal(DelegateStoreVerdict.RejectedMixedAggregate,
			DelegateRetentionRules.ValidateStore(true, null, mixedAggregate: true));
		Assert.Equal(DelegateStoreVerdict.RejectedUnknown,
			DelegateRetentionRules.ValidateStore(true, DelegateValueFact.UnknownValue(Nominal)));
	}

	/// <summary>
	/// A proven all-static aggregate store is accepted.
	/// </summary>
	[Fact]
	public void DelegateAllStaticAggregateStore()
	{
		Assert.Equal(DelegateStoreVerdict.Allowed,
			DelegateRetentionRules.ValidateStore(true, null, allStaticAggregate: true));
	}

	/// <summary>
	/// Option.None carries no active payload while unavailable option storage is invalid.
	/// </summary>
	[Fact]
	public void DelegateOptionalInactivePayload()
	{
		Assert.Equal(DelegateStoreVerdict.Allowed,
			DelegateRetentionRules.ValidateStore(true, null, optionalNone: true));
		Assert.Equal(DelegateStoreVerdict.RejectedInvalidOptional,
			DelegateRetentionRules.ValidateStore(true, null, optionalUnavailable: true));
	}

	/// <summary>
	/// Generic substitution cannot erase a parameter-derived marker.
	/// </summary>
	[Fact]
	public void DelegateGenericEscape()
	{
		var fact = DelegateValueFact.FromParameter(Nominal, [RetentionNode.Parameter(1)]).Project(Nominal);
		Assert.Equal(DelegateEscapeVerdict.RejectedParameterDerived, DelegateRetentionRules.ValidateEscape(fact));
		Assert.Equal(DelegateStoreVerdict.RejectedParameterDerived,
			DelegateRetentionRules.ValidateStore(true, fact));
	}

	/// <summary>
	/// The safe tier remains independent from raw unsafe pointers and Shared policy.
	/// </summary>
	[Fact]
	public void DelegateSafeTier()
	{
		Assert.False(DelegateRetentionRules.SharedPolicyActivated);
		Assert.False(BorrowCapabilityRules.SharedPolicyActivated);
		Assert.False(DelegateRetentionRules.IsRawUnsafePointer(TypeSymbol.Int));
	}

	/// <summary>
	/// An aggregate with any possible non-static alternative cannot be accepted as all-static.
	/// </summary>
	[Fact]
	public void DelegateAggregateAllStaticAndMixed()
	{
		var staticFact = DelegateValueFact.Static(Nominal);
		Assert.Equal(DelegateStoreVerdict.Allowed,
			DelegateRetentionRules.ValidateStore(true, staticFact));
		var mixed = DelegateValueFact.ScopedEnvironment(Nominal, RetentionNode.Context(0));
		Assert.Equal(DelegateStoreVerdict.RejectedEnvironmentContext,
			DelegateRetentionRules.ValidateStore(true, mixed));
	}

	/// <summary>
	/// A callback invalidation removes stale outcome proof.
	/// </summary>
	[Fact]
	public void CallbackInvalidatesOutcomeProof()
	{
		var proof = RetentionNode.Value(0);
		var origin = RetentionNode.Backing(0);
		var graph = RetentionGraph.Empty
			.MarkValidRoot(origin)
			.Bind(origin, ProvenanceFact.Static)
			.Bind(proof, ProvenanceFact.FromDependencies([origin]));
		Assert.True(graph.Validate(proof));
		Assert.False(BorrowCapabilityRules.InvalidateUnknownCall(graph, [origin]).Validate(proof));
	}

	/// <summary>
	/// Unknown callbacks widen possible targets conservatively.
	/// </summary>
	[Fact]
	public void UnknownCallbackWidensTargets()
	{
		var first = DelegateValueFact.Static(Nominal, RetentionNode.Static(0));
		var second = DelegateValueFact.ScopedEnvironment(Nominal, RetentionNode.Context(1));
		var joined = first.Join(second);
		Assert.Equal(DelegateContextKind.Unknown, joined.Context);
		Assert.Contains(RetentionNode.Static(0), joined.MayInvokeTargets);
		Assert.Equal(DelegateStoreVerdict.RejectedEnvironmentContext,
			DelegateRetentionRules.ValidateStore(true, second));
	}

	/// <summary>
	/// Callback changes retain dependencies before applying invalidation.
	/// </summary>
	[Fact]
	public void CallbackChangesAliasBeforeEffect()
	{
		var alias = RetentionNode.Value(1);
		var backing = RetentionNode.Backing(2);
		var graph = RetentionGraph.Empty
			.MarkValidRoot(backing)
			.Bind(backing, ProvenanceFact.Static)
			.Bind(alias, ProvenanceFact.FromDependencies([backing]));
		var changed = graph.Join(graph).Invalidate([backing]);
		Assert.True(changed.IsExpired(alias));
		Assert.False(changed.Validate(alias));
	}
}
