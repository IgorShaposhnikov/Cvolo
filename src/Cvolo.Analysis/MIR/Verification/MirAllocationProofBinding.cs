using System.Collections.Immutable;
using System.Globalization;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Link;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Exact final-proof binding for every allocation plan, selected provider,
/// allocator instance, cleanup receipt, panic plan, generated adapter and
/// target runtime input revision. A changed provider, layout, plan or graph
/// revision produces a different binding and invalidates old proofs.
/// </summary>
internal sealed record MirAllocationProofBinding(
	string GraphRevision,
	string BodyInstance,
	string TargetTriple,
	int PointerBytes,
	string AllocationPlanRevision,
	string PanicPlanRevision,
	string CleanupReceiptRevision,
	string CleanupReceiptInstance,
	string AdapterPlanRevision,
	string RuntimeInputRevision,
	string Digest)
{
	/// <summary>
	/// Captures the exact allocation/provider/runtime evidence consumed by
	/// final proof issuance. Missing, invalid or synthetic-only allocation
	/// plans refuse rather than becoming runtime authority.
	/// </summary>
	internal static MirAllocationProofBinding? Capture(MirBody graph, TargetContext target)
	{
		if (target is null || graph.BodyInstanceId is not { } instance || graph.CleanupReceipt is not { } receipt
			|| graph.NativeIntegerBits != target.PointerBytes * 8
			|| !ReferenceEquals(receipt.ElaboratedRevision, graph.Revision)
			|| !Equals(receipt.ElaboratedInstance, graph.BodyInstanceId)
			|| graph.AllocationPlans.IsDefault || graph.PanicPlans.IsDefault)
			return null;

		var planText = new List<string>();
		var hostedProviders = new SortedSet<string>(StringComparer.Ordinal);
		var seededAllocators = new SortedSet<string>(StringComparer.Ordinal);
		for (var index = 0; index < graph.AllocationPlans.Length; index++)
		{
			var plan = graph.AllocationPlans[index];
			if (plan is null || plan.Descriptor is null || plan.Mode == MirAllocationMode.Synthetic
				|| !MirAllocationPlanValidator.IsValid(graph, plan))
				return null;

			var descriptor = plan.Descriptor;
			var identity = MirAllocationContract.PlanIdentity(plan);
			var livePrefix = plan.LivePrefix is { } prefix
				? $"{prefix.LivePrefixCheck.Ordinal}:{prefix.DestroyElement.Ordinal}:{prefix.NextElement.Ordinal}:{prefix.ReleaseAllocator.Ordinal}:{prefix.InitializedExtent.ToString(CultureInfo.InvariantCulture)}"
				: "none";
			planText.Add($"{identity}|{plan.Mode}|{descriptor.Provider}|{descriptor.ProviderIdentity ?? string.Empty}|{plan.AllocatorInstanceIdentity ?? string.Empty}|{descriptor.Type.ToDebugString()}|{descriptor.ElementType.ToDebugString()}|{descriptor.ElementCount.ToString(CultureInfo.InvariantCulture)}|{descriptor.ElementSize.ToString(CultureInfo.InvariantCulture)}|{descriptor.ElementStride.ToString(CultureInfo.InvariantCulture)}|{descriptor.ElementAlignment.ToString(CultureInfo.InvariantCulture)}|{descriptor.LayoutProvenance ?? string.Empty}|{descriptor.DynamicElementCount}|{livePrefix}");
			if (descriptor.Provider == MirAllocationProvider.Hosted)
			{
				if (string.IsNullOrWhiteSpace(descriptor.ProviderIdentity)
					|| string.IsNullOrWhiteSpace(plan.AllocatorInstanceIdentity))
					return null;

				hostedProviders.Add(descriptor.ProviderIdentity);
				seededAllocators.Add(plan.AllocatorInstanceIdentity);
			}
		}

		// Every real heap reservation must have exactly one admitted real
		// plan. A synthetic-only fixture cannot enter final proof issuance.
		foreach (var block in graph.Blocks)
		{
			for (var ordinal = 0; ordinal < block.Instructions.Length; ordinal++)
			{
				if (block.Instructions[ordinal] is not MirHeapReserve reserve)
					continue;

				var place = new MirPlaceId(block.Id, ordinal);
				var matches = graph.AllocationPlans.Where(plan => plan is not null
					&& plan.Mode != MirAllocationMode.Synthetic && plan.Reservation == place
					&& plan.Local == reserve.Local && plan.Descriptor is not null
					&& plan.Descriptor.Type.Equals(reserve.Type)).ToArray();
				if (matches.Length != 1 || !MirAllocationPlanValidator.IsValid(graph, matches[0]))
					return null;
			}
		}

		var panicText = new List<string>();
		for (var index = 0; index < graph.PanicPlans.Length; index++)
		{
			var panic = graph.PanicPlans[index];
			if (panic is null || !MirPanicPlanValidator.IsValid(graph, panic))
				return null;

			var payload = panic.Payload;
			var payloadText = payload is null
				? "none"
				: $"{payload.Revision.ToString(CultureInfo.InvariantCulture)}|{payload.Reason}|{payload.StaticDiagnostic ?? string.Empty}|{payload.StaticDiagnosticByteLength.ToString(CultureInfo.InvariantCulture)}";
			panicText.Add($"{index.ToString(CultureInfo.InvariantCulture)}|{panic.HandlerIdentity}|{panic.PanicBlock.Ordinal.ToString(CultureInfo.InvariantCulture)}|{panic.Origin.FilePath}|{payloadText}");
		}

		var reachableTraps = 0;
		var flow = MirControlFlow.Create(graph);
		foreach (var block in graph.Blocks)
		{
			if (block.Terminator is not MirTrap || flow is not null && !flow.IsReachable(block.Id))
				continue;

			reachableTraps++;
			var trapPlans = graph.PanicPlans.Where(plan => plan is not null && plan.PanicBlock == block.Id).ToArray();
			if (trapPlans.Length != 1 || trapPlans[0] is not { Payload.Reason: not MirPanicReasonCode.None })
				return null;
		}

		if (reachableTraps != graph.PanicPlans.Length)
			return null;

		var planRevision = VerifiedPublicationBoundary.Hash(string.Join("\n", planText));
		var panicRevision = VerifiedPublicationBoundary.Hash(string.Join("\n", panicText));
		var receiptRevision = receipt.ElaboratedRevision.Identity.ToString(CultureInfo.InvariantCulture);
		var receiptInstance = instance.ToString();
		var adapterText = $"allocator:{RuntimeRequirementCollector.AllocatorAdapterSymbol}|providers:{string.Join(",", hostedProviders)}|instances:{string.Join(",", seededAllocators)}|deallocator:{RuntimeRequirementCollector.DeallocatorAdapterSymbol}|panic:{RuntimeRequirementCollector.PanicAdapterSymbol}|panicPlans:{panicRevision}";
		var adapterRevision = VerifiedPublicationBoundary.Hash(adapterText);
		var runtimeInputText = $"{target.Triple}|{target.PointerBytes.ToString(CultureInfo.InvariantCulture)}|{target.LayoutProvenance}|{planRevision}|{panicRevision}|{adapterRevision}|{receiptRevision}|{receiptInstance}";
		var runtimeInputRevision = VerifiedPublicationBoundary.Hash(runtimeInputText);
		var digest = VerifiedPublicationBoundary.Hash(
			$"{graph.Revision.Identity.ToString(CultureInfo.InvariantCulture)}|{instance}|{target.Triple}|{target.PointerBytes.ToString(CultureInfo.InvariantCulture)}|{planRevision}|{panicRevision}|{receiptRevision}|{receiptInstance}|{adapterRevision}|{runtimeInputRevision}");
		return new MirAllocationProofBinding(
			graph.Revision.Identity.ToString(CultureInfo.InvariantCulture), instance.ToString(), target.Triple,
			target.PointerBytes, planRevision, panicRevision, receiptRevision, receiptInstance, adapterRevision,
			runtimeInputRevision, digest);
	}

	/// <summary>
	/// Checks exact graph, target and runtime-input binding equality against
	/// freshly captured evidence. Stale or forged receipts never match.
	/// </summary>
	internal bool Matches(MirBody graph, TargetContext target)
	{
		return Capture(graph, target) is { } fresh && Equals(fresh);
	}

	/// <summary>
	/// Checks graph-local plan, panic, adapter and receipt evidence while
	/// retaining the target triple and pointer width for target validation.
	/// The target-specific runtime revision is checked by the target-bound
	/// match overload, not inferred from a synthetic layout probe.
	/// </summary>
	internal bool Matches(MirBody graph)
	{
		if (graph.Revision.Identity.ToString(CultureInfo.InvariantCulture) != GraphRevision
			|| graph.BodyInstanceId?.ToString() != BodyInstance
			|| graph.CleanupReceipt is not { } receipt
			|| receipt.ElaboratedRevision.Identity.ToString(CultureInfo.InvariantCulture) != CleanupReceiptRevision
			|| receipt.ElaboratedInstance?.ToString() != CleanupReceiptInstance)
			return false;

		var probe = TargetContext.CreateLayoutProbe(TargetTriple, PointerBytes, null);
		if (Capture(graph, probe) is not { } fresh)
			return false;

		return fresh.GraphRevision == GraphRevision
			&& fresh.BodyInstance == BodyInstance
			&& fresh.TargetTriple == TargetTriple
			&& fresh.PointerBytes == PointerBytes
			&& fresh.AllocationPlanRevision == AllocationPlanRevision
			&& fresh.PanicPlanRevision == PanicPlanRevision
			&& fresh.CleanupReceiptRevision == CleanupReceiptRevision
			&& fresh.CleanupReceiptInstance == CleanupReceiptInstance
			&& fresh.AdapterPlanRevision == AdapterPlanRevision;
	}
}
