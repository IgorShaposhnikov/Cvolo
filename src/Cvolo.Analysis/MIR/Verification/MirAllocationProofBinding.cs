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
		if (target is null)
			return null;

		if (graph.BodyInstanceId is not { } instance)
			return null;

		if (graph.CleanupReceipt is not { } receipt)
			return null;

		if (graph.NativeIntegerBits != target.PointerBytes * 8)
			return null;

		if (!ReferenceEquals(receipt.ElaboratedRevision, graph.Revision))
			return null;

		if (!Equals(receipt.ElaboratedInstance, graph.BodyInstanceId))
			return null;

		if (graph.AllocationPlans.IsDefault || graph.PanicPlans.IsDefault)
			return null;

		var planText = new List<string>();
		var hostedProviders = new SortedSet<string>(StringComparer.Ordinal);
		var seededAllocators = new SortedSet<string>(StringComparer.Ordinal);
		for (var index = 0; index < graph.AllocationPlans.Length; index++)
		{
			var plan = graph.AllocationPlans[index];
			if (plan is null || plan.Descriptor is null)
				return null;

			if (plan.Mode == MirAllocationMode.Synthetic)
				return null;

			if (!MirAllocationPlanValidator.IsValid(graph, plan))
				return null;

			var descriptor = plan.Descriptor;
			var identity = MirAllocationContract.PlanIdentity(plan);
			var livePrefix = plan.LivePrefix is { } prefix
				? $"{prefix.LivePrefixCheck.Ordinal}:{prefix.DestroyElement.Ordinal}:{prefix.NextElement.Ordinal}:{prefix.ReleaseAllocator.Ordinal}:{prefix.InitializedExtent.ToString(CultureInfo.InvariantCulture)}"
				: "none";
			var planEntry = $"{identity}|{plan.Mode}|{descriptor.Provider}|{descriptor.ProviderIdentity ?? string.Empty}|{plan.AllocatorInstanceIdentity ?? string.Empty}|{descriptor.Type.ToDebugString()}|{descriptor.ElementType.ToDebugString()}|{descriptor.ElementCount.ToString(CultureInfo.InvariantCulture)}|{descriptor.ElementSize.ToString(CultureInfo.InvariantCulture)}|{descriptor.ElementStride.ToString(CultureInfo.InvariantCulture)}|{descriptor.ElementAlignment.ToString(CultureInfo.InvariantCulture)}|{descriptor.LayoutProvenance ?? string.Empty}|{descriptor.DynamicElementCount}|{livePrefix}";
			planText.Add(planEntry);

			if (descriptor.Provider == MirAllocationProvider.Hosted)
			{
				if (string.IsNullOrWhiteSpace(descriptor.ProviderIdentity)
					|| string.IsNullOrWhiteSpace(plan.AllocatorInstanceIdentity))
				{
					return null;
				}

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
				var matches = graph.AllocationPlans
					.Where(plan => MatchesReservationPlan(plan, place, reserve))
					.ToArray();
				if (matches.Length != 1)
					return null;

				if (!MirAllocationPlanValidator.IsValid(graph, matches[0]))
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
			var panicEntry = $"{index.ToString(CultureInfo.InvariantCulture)}|{panic.HandlerIdentity}|{panic.PanicBlock.Ordinal.ToString(CultureInfo.InvariantCulture)}|{panic.Origin.FilePath}|{payloadText}";
			panicText.Add(panicEntry);
		}

		var reachableTraps = 0;
		var flow = MirControlFlow.Create(graph);
		foreach (var block in graph.Blocks)
		{
			if (block.Terminator is not MirTrap)
				continue;

			if (flow is not null && !flow.IsReachable(block.Id))
				continue;

			reachableTraps++;
			var trapPlans = graph.PanicPlans
				.Where(plan => plan is not null && plan.PanicBlock == block.Id)
				.ToArray();
			if (trapPlans.Length != 1)
				return null;

			if (trapPlans[0] is not { Payload.Reason: not MirPanicReasonCode.None })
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
		var digestInput = $"{graph.Revision.Identity.ToString(CultureInfo.InvariantCulture)}|{instance}|{target.Triple}|{target.PointerBytes.ToString(CultureInfo.InvariantCulture)}|{planRevision}|{panicRevision}|{receiptRevision}|{receiptInstance}|{adapterRevision}|{runtimeInputRevision}";
		var digest = VerifiedPublicationBoundary.Hash(digestInput);

		return new MirAllocationProofBinding(
			graph.Revision.Identity.ToString(CultureInfo.InvariantCulture), instance.ToString(), target.Triple,
			target.PointerBytes, planRevision, panicRevision, receiptRevision, receiptInstance, adapterRevision,
			runtimeInputRevision, digest);

		// <summary>
		// Selects the admitted non-synthetic plan for one real heap reservation.
		// </summary>
		bool MatchesReservationPlan(MirAllocationPlan candidate, MirPlaceId place, MirHeapReserve reserve)
		{
			if (candidate is null)
				return false;

			if (candidate.Mode == MirAllocationMode.Synthetic)
				return false;

			if (candidate.Reservation != place)
				return false;

			if (candidate.Local != reserve.Local)
				return false;

			if (candidate.Descriptor is null)
				return false;

			return candidate.Descriptor.Type.Equals(reserve.Type);
		}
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
		if (graph.Revision.Identity.ToString(CultureInfo.InvariantCulture) != GraphRevision)
			return false;

		if (graph.BodyInstanceId?.ToString() != BodyInstance)
			return false;

		if (graph.CleanupReceipt is not { } receipt)
			return false;

		if (receipt.ElaboratedRevision.Identity.ToString(CultureInfo.InvariantCulture) != CleanupReceiptRevision)
			return false;

		if (receipt.ElaboratedInstance?.ToString() != CleanupReceiptInstance)
			return false;

		var probe = TargetContext.CreateLayoutProbe(TargetTriple, PointerBytes, null);
		if (Capture(graph, probe) is not { } fresh)
			return false;

		if (fresh.GraphRevision != GraphRevision)
			return false;

		if (fresh.BodyInstance != BodyInstance)
			return false;

		if (fresh.TargetTriple != TargetTriple)
			return false;

		if (fresh.PointerBytes != PointerBytes)
			return false;

		if (fresh.AllocationPlanRevision != AllocationPlanRevision)
			return false;

		if (fresh.PanicPlanRevision != PanicPlanRevision)
			return false;

		if (fresh.CleanupReceiptRevision != CleanupReceiptRevision)
			return false;

		if (fresh.CleanupReceiptInstance != CleanupReceiptInstance)
			return false;

		return fresh.AdapterPlanRevision == AdapterPlanRevision;
	}
}
