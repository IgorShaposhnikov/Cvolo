using System.Collections.Immutable;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Roots the immutable collection instantiations that the reflective graph remapper
/// invokes at runtime so NativeAOT builds contain their generic code.
/// </summary>
internal static class MirGraphRemapAot
{
	/// <summary>
	/// Forces every instantiation used by <see cref="MirGraphRemap"/> to be compiled.
	/// </summary>
	internal static void EnsureInstantiations()
	{
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.ABI.AbiScalarConversion>(global::System.Array.Empty<global::Cvolo.Analysis.ABI.AbiScalarConversion>());
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.Effects.EffectCapabilityRequirement>(global::System.Array.Empty<global::Cvolo.Analysis.Effects.EffectCapabilityRequirement>());
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.Effects.EffectEvent>(global::System.Array.Empty<global::Cvolo.Analysis.Effects.EffectEvent>());
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.Effects.EffectFactChange>(global::System.Array.Empty<global::Cvolo.Analysis.Effects.EffectFactChange>());
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.Effects.EffectInvalidation>(global::System.Array.Empty<global::Cvolo.Analysis.Effects.EffectInvalidation>());
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.Effects.EffectPrecondition>(global::System.Array.Empty<global::Cvolo.Analysis.Effects.EffectPrecondition>());
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.Effects.OutcomeKey>(global::System.Array.Empty<global::Cvolo.Analysis.Effects.OutcomeKey>());
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.HIR.HirCaptureSlot>(global::System.Array.Empty<global::Cvolo.Analysis.HIR.HirCaptureSlot>());
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.HIR.HirLocal>(global::System.Array.Empty<global::Cvolo.Analysis.HIR.HirLocal>());
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.HIR.HirLocalId>(global::System.Array.Empty<global::Cvolo.Analysis.HIR.HirLocalId>());
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.HIR.HirRegionId>(global::System.Array.Empty<global::Cvolo.Analysis.HIR.HirRegionId>());
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.MIR.CleanupAction>(global::System.Array.Empty<global::Cvolo.Analysis.MIR.CleanupAction>());
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.MIR.MirAllocationPlan>(global::System.Array.Empty<global::Cvolo.Analysis.MIR.MirAllocationPlan>());
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.MIR.MirAnalysisFactRecord>(global::System.Array.Empty<global::Cvolo.Analysis.MIR.MirAnalysisFactRecord>());
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.MIR.MirAsmOperand>(global::System.Array.Empty<global::Cvolo.Analysis.MIR.MirAsmOperand>());
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.MIR.MirBlock>(global::System.Array.Empty<global::Cvolo.Analysis.MIR.MirBlock>());
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.MIR.MirBoundCleanupStep>(global::System.Array.Empty<global::Cvolo.Analysis.MIR.MirBoundCleanupStep>());
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.MIR.MirCleanupAction>(global::System.Array.Empty<global::Cvolo.Analysis.MIR.MirCleanupAction>());
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.MIR.MirCleanupEffect>(global::System.Array.Empty<global::Cvolo.Analysis.MIR.MirCleanupEffect>());
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.MIR.MirCleanupRoute>(global::System.Array.Empty<global::Cvolo.Analysis.MIR.MirCleanupRoute>());
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.MIR.MirDeferDispatchArm>(global::System.Array.Empty<global::Cvolo.Analysis.MIR.MirDeferDispatchArm>());
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.MIR.MirDeferSnapshot>(global::System.Array.Empty<global::Cvolo.Analysis.MIR.MirDeferSnapshot>());
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.MIR.MirDelegateCapturePlan>(global::System.Array.Empty<global::Cvolo.Analysis.MIR.MirDelegateCapturePlan>());
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.MIR.MirDropStepKind>(global::System.Array.Empty<global::Cvolo.Analysis.MIR.MirDropStepKind>());
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.MIR.MirEdgeEntry>(global::System.Array.Empty<global::Cvolo.Analysis.MIR.MirEdgeEntry>());
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.MIR.MirFieldValue>(global::System.Array.Empty<global::Cvolo.Analysis.MIR.MirFieldValue>());
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.MIR.MirInstruction>(global::System.Array.Empty<global::Cvolo.Analysis.MIR.MirInstruction>());
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.MIR.MirLogicalProjection>(global::System.Array.Empty<global::Cvolo.Analysis.MIR.MirLogicalProjection>());
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.MIR.MirObligationEntry>(global::System.Array.Empty<global::Cvolo.Analysis.MIR.MirObligationEntry>());
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.MIR.MirObligationKind>(global::System.Array.Empty<global::Cvolo.Analysis.MIR.MirObligationKind>());
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.MIR.MirOperandClass>(global::System.Array.Empty<global::Cvolo.Analysis.MIR.MirOperandClass>());
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.MIR.MirPanicPlan>(global::System.Array.Empty<global::Cvolo.Analysis.MIR.MirPanicPlan>());
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.MIR.MirPhysicalEdge>(global::System.Array.Empty<global::Cvolo.Analysis.MIR.MirPhysicalEdge>());
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.MIR.MirPhysicalSwitchArm>(global::System.Array.Empty<global::Cvolo.Analysis.MIR.MirPhysicalSwitchArm>());
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.MIR.MirPlaceEntry>(global::System.Array.Empty<global::Cvolo.Analysis.MIR.MirPlaceEntry>());
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.MIR.MirPlaceId>(global::System.Array.Empty<global::Cvolo.Analysis.MIR.MirPlaceId>());
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.MIR.MirRegionFact>(global::System.Array.Empty<global::Cvolo.Analysis.MIR.MirRegionFact>());
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.MIR.MirScalarModulePlan.Body>(global::System.Array.Empty<global::Cvolo.Analysis.MIR.MirScalarModulePlan.Body>());
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.MIR.MirScope>(global::System.Array.Empty<global::Cvolo.Analysis.MIR.MirScope>());
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.MIR.MirSelectedPlanRef>(global::System.Array.Empty<global::Cvolo.Analysis.MIR.MirSelectedPlanRef>());
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.MIR.MirSourceOrigin>(global::System.Array.Empty<global::Cvolo.Analysis.MIR.MirSourceOrigin>());
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.MIR.MirSwitchCase>(global::System.Array.Empty<global::Cvolo.Analysis.MIR.MirSwitchCase>());
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.MIR.MirTextPlan>(global::System.Array.Empty<global::Cvolo.Analysis.MIR.MirTextPlan>());
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.MIR.MirTypedValueEntry>(global::System.Array.Empty<global::Cvolo.Analysis.MIR.MirTypedValueEntry>());
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.MIR.MirValueId>(global::System.Array.Empty<global::Cvolo.Analysis.MIR.MirValueId>());
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.MIR.OwnerObligationId>(global::System.Array.Empty<global::Cvolo.Analysis.MIR.OwnerObligationId>());
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.Ownership.OwnershipStructStatePlan.FieldSlot>(global::System.Array.Empty<global::Cvolo.Analysis.Ownership.OwnershipStructStatePlan.FieldSlot>());
		_ = ImmutableArray.CreateRange<global::Cvolo.Analysis.Symbols.Base.TypeIdentity>(global::System.Array.Empty<global::Cvolo.Analysis.Symbols.Base.TypeIdentity>());
		_ = ImmutableArray.CreateRange<global::System.Int32>(global::System.Array.Empty<global::System.Int32>());
		_ = ImmutableArray.CreateRange<global::System.String>(global::System.Array.Empty<global::System.String>());
		_ = ImmutableArray.CreateRange<global::System.ValueTuple<global::System.Int32, global::Cvolo.Analysis.Symbols.Base.TypeIdentity>>(global::System.Array.Empty<global::System.ValueTuple<global::System.Int32, global::Cvolo.Analysis.Symbols.Base.TypeIdentity>>());
		_ = ImmutableDictionary.CreateRange<global::Cvolo.Analysis.HIR.HirBodyRevision, global::Cvolo.Analysis.HIR.HirBody>(global::System.Array.Empty<global::System.Collections.Generic.KeyValuePair<global::Cvolo.Analysis.HIR.HirBodyRevision, global::Cvolo.Analysis.HIR.HirBody>>());
		_ = ImmutableDictionary.CreateRange<global::Cvolo.Analysis.HIR.HirLocalId, global::Cvolo.Analysis.MIR.MirArrayStateFlow.Mask>(global::System.Array.Empty<global::System.Collections.Generic.KeyValuePair<global::Cvolo.Analysis.HIR.HirLocalId, global::Cvolo.Analysis.MIR.MirArrayStateFlow.Mask>>());
		_ = ImmutableDictionary.CreateRange<global::Cvolo.Analysis.HIR.HirLocalId, global::Cvolo.Analysis.MIR.MirOriginFact>(global::System.Array.Empty<global::System.Collections.Generic.KeyValuePair<global::Cvolo.Analysis.HIR.HirLocalId, global::Cvolo.Analysis.MIR.MirOriginFact>>());
		_ = ImmutableDictionary.CreateRange<global::Cvolo.Analysis.HIR.HirOrigin, global::Cvolo.Analysis.MIR.MirDebugLocation>(global::System.Array.Empty<global::System.Collections.Generic.KeyValuePair<global::Cvolo.Analysis.HIR.HirOrigin, global::Cvolo.Analysis.MIR.MirDebugLocation>>());
		_ = ImmutableDictionary.CreateRange<global::Cvolo.Analysis.MIR.AllocationObligationId, global::Cvolo.Analysis.MIR.AllocationObligation>(global::System.Array.Empty<global::System.Collections.Generic.KeyValuePair<global::Cvolo.Analysis.MIR.AllocationObligationId, global::Cvolo.Analysis.MIR.AllocationObligation>>());
		_ = ImmutableDictionary.CreateRange<global::Cvolo.Analysis.MIR.MirBlockId, global::Cvolo.Analysis.MIR.MirArrayStateFlow.Mask>(global::System.Array.Empty<global::System.Collections.Generic.KeyValuePair<global::Cvolo.Analysis.MIR.MirBlockId, global::Cvolo.Analysis.MIR.MirArrayStateFlow.Mask>>());
		_ = ImmutableDictionary.CreateRange<global::Cvolo.Analysis.MIR.MirBlockId, global::Cvolo.Analysis.MIR.MirOriginFact>(global::System.Array.Empty<global::System.Collections.Generic.KeyValuePair<global::Cvolo.Analysis.MIR.MirBlockId, global::Cvolo.Analysis.MIR.MirOriginFact>>());
		_ = ImmutableDictionary.CreateRange<global::Cvolo.Analysis.MIR.MirExitSite, global::Cvolo.Analysis.MIR.ExitActionPlan>(global::System.Array.Empty<global::System.Collections.Generic.KeyValuePair<global::Cvolo.Analysis.MIR.MirExitSite, global::Cvolo.Analysis.MIR.ExitActionPlan>>());
		_ = ImmutableDictionary.CreateRange<global::Cvolo.Analysis.MIR.MirExitSite, global::System.Collections.Immutable.ImmutableArray<global::Cvolo.Analysis.MIR.MirBackingDisposition>>(global::System.Array.Empty<global::System.Collections.Generic.KeyValuePair<global::Cvolo.Analysis.MIR.MirExitSite, global::System.Collections.Immutable.ImmutableArray<global::Cvolo.Analysis.MIR.MirBackingDisposition>>>());
		_ = ImmutableDictionary.CreateRange<global::Cvolo.Analysis.MIR.MirExitSite, global::System.Collections.Immutable.ImmutableArray<global::Cvolo.Analysis.MIR.MirLocalCleanup>>(global::System.Array.Empty<global::System.Collections.Generic.KeyValuePair<global::Cvolo.Analysis.MIR.MirExitSite, global::System.Collections.Immutable.ImmutableArray<global::Cvolo.Analysis.MIR.MirLocalCleanup>>>());
		_ = ImmutableDictionary.CreateRange<global::Cvolo.Analysis.MIR.MirFlowPosition, global::System.Collections.Immutable.ImmutableHashSet<global::Cvolo.Analysis.HIR.HirLocalId>>(global::System.Array.Empty<global::System.Collections.Generic.KeyValuePair<global::Cvolo.Analysis.MIR.MirFlowPosition, global::System.Collections.Immutable.ImmutableHashSet<global::Cvolo.Analysis.HIR.HirLocalId>>>());
		_ = ImmutableDictionary.CreateRange<global::Cvolo.Analysis.MIR.MirFlowPosition, global::System.Collections.Immutable.ImmutableHashSet<global::Cvolo.Analysis.MIR.MirValueId>>(global::System.Array.Empty<global::System.Collections.Generic.KeyValuePair<global::Cvolo.Analysis.MIR.MirFlowPosition, global::System.Collections.Immutable.ImmutableHashSet<global::Cvolo.Analysis.MIR.MirValueId>>>());
		_ = ImmutableDictionary.CreateRange<global::Cvolo.Analysis.MIR.MirInstruction, global::Cvolo.Analysis.MIR.MirPlaceId>(global::System.Array.Empty<global::System.Collections.Generic.KeyValuePair<global::Cvolo.Analysis.MIR.MirInstruction, global::Cvolo.Analysis.MIR.MirPlaceId>>());
		_ = ImmutableDictionary.CreateRange<global::Cvolo.Analysis.MIR.MirSwitch, global::Cvolo.Analysis.MIR.MirPhysicalSwitch>(global::System.Array.Empty<global::System.Collections.Generic.KeyValuePair<global::Cvolo.Analysis.MIR.MirSwitch, global::Cvolo.Analysis.MIR.MirPhysicalSwitch>>());
		_ = ImmutableDictionary.CreateRange<global::Cvolo.Analysis.MIR.MirValueId, global::Cvolo.Analysis.MIR.MirArrayStateFlow.Mask>(global::System.Array.Empty<global::System.Collections.Generic.KeyValuePair<global::Cvolo.Analysis.MIR.MirValueId, global::Cvolo.Analysis.MIR.MirArrayStateFlow.Mask>>());
		_ = ImmutableDictionary.CreateRange<global::Cvolo.Analysis.MIR.MirValueId, global::Cvolo.Analysis.MIR.MirOriginFact>(global::System.Array.Empty<global::System.Collections.Generic.KeyValuePair<global::Cvolo.Analysis.MIR.MirValueId, global::Cvolo.Analysis.MIR.MirOriginFact>>());
		_ = ImmutableDictionary.CreateRange<global::Cvolo.Analysis.MIR.OwnerObligationId, global::Cvolo.Analysis.MIR.OwnerObligation>(global::System.Array.Empty<global::System.Collections.Generic.KeyValuePair<global::Cvolo.Analysis.MIR.OwnerObligationId, global::Cvolo.Analysis.MIR.OwnerObligation>>());
		_ = ImmutableDictionary.CreateRange<global::Cvolo.Analysis.MIR.OwnerObligationId, global::Cvolo.Analysis.MIR.OwnerRequiredDisposition>(global::System.Array.Empty<global::System.Collections.Generic.KeyValuePair<global::Cvolo.Analysis.MIR.OwnerObligationId, global::Cvolo.Analysis.MIR.OwnerRequiredDisposition>>());
		_ = ImmutableDictionary.CreateRange<global::Cvolo.Analysis.Symbols.Base.TypeIdentity, global::Cvolo.Analysis.ABI.AbiSignaturePlan>(global::System.Array.Empty<global::System.Collections.Generic.KeyValuePair<global::Cvolo.Analysis.Symbols.Base.TypeIdentity, global::Cvolo.Analysis.ABI.AbiSignaturePlan>>());
		_ = ImmutableDictionary.CreateRange<global::Cvolo.Analysis.Symbols.Base.TypeIdentity, global::Cvolo.Analysis.HIR.HirGlobalStorage>(global::System.Array.Empty<global::System.Collections.Generic.KeyValuePair<global::Cvolo.Analysis.Symbols.Base.TypeIdentity, global::Cvolo.Analysis.HIR.HirGlobalStorage>>());
		_ = ImmutableDictionary.CreateRange<global::Cvolo.Analysis.Symbols.Base.TypeIdentity, global::Cvolo.Analysis.HIR.HirStorageShape>(global::System.Array.Empty<global::System.Collections.Generic.KeyValuePair<global::Cvolo.Analysis.Symbols.Base.TypeIdentity, global::Cvolo.Analysis.HIR.HirStorageShape>>());
		_ = ImmutableDictionary.CreateRange<global::Cvolo.Analysis.Symbols.Base.TypeIdentity, global::Cvolo.Analysis.Layout.StructLayoutPlan>(global::System.Array.Empty<global::System.Collections.Generic.KeyValuePair<global::Cvolo.Analysis.Symbols.Base.TypeIdentity, global::Cvolo.Analysis.Layout.StructLayoutPlan>>());
		_ = ImmutableDictionary.CreateRange<global::Cvolo.Analysis.Symbols.Base.TypeIdentity, global::Cvolo.Analysis.MIR.MirBody>(global::System.Array.Empty<global::System.Collections.Generic.KeyValuePair<global::Cvolo.Analysis.Symbols.Base.TypeIdentity, global::Cvolo.Analysis.MIR.MirBody>>());
		_ = ImmutableDictionary.CreateRange<global::Cvolo.Analysis.Symbols.Base.TypeIdentity, global::Cvolo.Analysis.MIR.MirOriginFact>(global::System.Array.Empty<global::System.Collections.Generic.KeyValuePair<global::Cvolo.Analysis.Symbols.Base.TypeIdentity, global::Cvolo.Analysis.MIR.MirOriginFact>>());
		_ = ImmutableDictionary.CreateRange<global::Cvolo.Analysis.Symbols.Base.TypeIdentity, global::Cvolo.Analysis.MIR.MirResultWriteEffects>(global::System.Array.Empty<global::System.Collections.Generic.KeyValuePair<global::Cvolo.Analysis.Symbols.Base.TypeIdentity, global::Cvolo.Analysis.MIR.MirResultWriteEffects>>());
		_ = ImmutableDictionary.CreateRange<global::Cvolo.Analysis.Symbols.Base.TypeIdentity, global::Cvolo.Analysis.MIR.MirScalarModulePlan.Body>(global::System.Array.Empty<global::System.Collections.Generic.KeyValuePair<global::Cvolo.Analysis.Symbols.Base.TypeIdentity, global::Cvolo.Analysis.MIR.MirScalarModulePlan.Body>>());
		_ = ImmutableDictionary.CreateRange<global::Cvolo.Analysis.Symbols.Base.TypeIdentity, global::Cvolo.Analysis.MIR.MirScalarModulePlan.ImportedTarget>(global::System.Array.Empty<global::System.Collections.Generic.KeyValuePair<global::Cvolo.Analysis.Symbols.Base.TypeIdentity, global::Cvolo.Analysis.MIR.MirScalarModulePlan.ImportedTarget>>());
		_ = ImmutableDictionary.CreateRange<global::Cvolo.Analysis.Symbols.Base.TypeIdentity, global::Cvolo.Analysis.MIR.MirScalarModulePlan.NativeTarget>(global::System.Array.Empty<global::System.Collections.Generic.KeyValuePair<global::Cvolo.Analysis.Symbols.Base.TypeIdentity, global::Cvolo.Analysis.MIR.MirScalarModulePlan.NativeTarget>>());
		_ = ImmutableDictionary.CreateRange<global::Cvolo.Analysis.Symbols.Base.TypeIdentity, global::Cvolo.Analysis.Symbols.Base.TypeSymbol>(global::System.Array.Empty<global::System.Collections.Generic.KeyValuePair<global::Cvolo.Analysis.Symbols.Base.TypeIdentity, global::Cvolo.Analysis.Symbols.Base.TypeSymbol>>());
		_ = ImmutableDictionary.CreateRange<global::Cvolo.Analysis.Symbols.Base.TypeIdentity, global::System.Collections.Immutable.ImmutableArray<global::Cvolo.Analysis.MIR.MirDropStep>>(global::System.Array.Empty<global::System.Collections.Generic.KeyValuePair<global::Cvolo.Analysis.Symbols.Base.TypeIdentity, global::System.Collections.Immutable.ImmutableArray<global::Cvolo.Analysis.MIR.MirDropStep>>>());
		_ = ImmutableDictionary.CreateRange<global::Cvolo.Analysis.Symbols.Base.TypeIdentity, global::System.Collections.Immutable.ImmutableHashSet<global::System.Int32>>(global::System.Array.Empty<global::System.Collections.Generic.KeyValuePair<global::Cvolo.Analysis.Symbols.Base.TypeIdentity, global::System.Collections.Immutable.ImmutableHashSet<global::System.Int32>>>());
		_ = ImmutableDictionary.CreateRange<global::System.Int32, global::Cvolo.Analysis.MIR.MirArrayStateFlow.Availability>(global::System.Array.Empty<global::System.Collections.Generic.KeyValuePair<global::System.Int32, global::Cvolo.Analysis.MIR.MirArrayStateFlow.Availability>>());
		_ = ImmutableDictionary.CreateRange<global::System.Int32, global::Cvolo.Analysis.MIR.MirOriginFact>(global::System.Array.Empty<global::System.Collections.Generic.KeyValuePair<global::System.Int32, global::Cvolo.Analysis.MIR.MirOriginFact>>());
		_ = ImmutableDictionary.CreateRange<global::System.String, global::Cvolo.Analysis.MIR.MirScalarModulePlan.Body>(global::System.Array.Empty<global::System.Collections.Generic.KeyValuePair<global::System.String, global::Cvolo.Analysis.MIR.MirScalarModulePlan.Body>>());
		_ = ImmutableDictionary.CreateRange<global::System.String, global::System.String>(global::System.Array.Empty<global::System.Collections.Generic.KeyValuePair<global::System.String, global::System.String>>());
		_ = ImmutableDictionary.CreateRange<global::System.ValueTuple<global::Cvolo.Analysis.HIR.HirRegionId, global::Cvolo.Analysis.HIR.HirLocalId>, global::Cvolo.Analysis.MIR.MirOriginFact>(global::System.Array.Empty<global::System.Collections.Generic.KeyValuePair<global::System.ValueTuple<global::Cvolo.Analysis.HIR.HirRegionId, global::Cvolo.Analysis.HIR.HirLocalId>, global::Cvolo.Analysis.MIR.MirOriginFact>>());
	}
}
