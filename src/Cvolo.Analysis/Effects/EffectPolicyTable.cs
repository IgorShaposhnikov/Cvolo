using System.Collections.Immutable;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Ownership;

namespace Cvolo.Analysis.Effects;

/// <summary>
/// Closed operation families recognized by the effect policy.
/// </summary>
internal enum EffectOperationFamily
{
	None = 0,
	StorageFlow,
	CallEffectsClassification,
	OwnerMoveEffect,
	CleanupElaboration,
	ExitProjection,
	DeferredCleanup,
	DynamicIndexedLiveGuard,
	SharedBorrowEffect
}

/// <summary>
/// Normative source family for an effect authorization row.
/// </summary>
internal enum EffectNormativeBasis
{
	None = 0,
	EffectDomain,
	CallPreservation,
	CleanupElaboration,
	ExitProjection,
	DeferredDischarge,
	DynamicLiveness,
	SharedPolicy
}

/// <summary>
/// One closed effect permission row with normative source, precondition,
/// transition and hard-block diagnostic.
/// </summary>
internal sealed record EffectPolicyRow(
	EffectOperationFamily Operation,
	OwnershipPolicyGate Gate,
	OwnershipPermissionStatus Status,
	EffectNormativeBasis Basis,
	string NormativeReference,
	string Precondition,
	string Transition,
	string Diagnostic,
	bool Active)
{
	internal bool IsApproved => Active && Status == OwnershipPermissionStatus.Approved;

	internal bool IsClosed()
	{
		return Operation != EffectOperationFamily.None
			&& Enum.IsDefined(Operation)
			&& Enum.IsDefined(Gate)
			&& Enum.IsDefined(Status)
			&& Basis != EffectNormativeBasis.None
			&& Enum.IsDefined(Basis)
			&& !string.IsNullOrWhiteSpace(NormativeReference)
			&& !string.IsNullOrWhiteSpace(Precondition)
			&& !string.IsNullOrWhiteSpace(Transition)
			&& !string.IsNullOrWhiteSpace(Diagnostic)
			&& (Status != OwnershipPermissionStatus.Approved || Active);
	}
}

/// <summary>
/// Authoritative effect permission table consumed by the same MIR policy
/// verifier as ownership. Missing, disabled or unknown effect permissions are
/// hard blocks rather than inferred allowances.
/// </summary>
internal static class EffectPolicyTable
{
	private static readonly ImmutableArray<EffectPolicyRow> PolicyRows = Build();
	private static readonly ImmutableDictionary<EffectOperationFamily, EffectPolicyRow> ByOperation =
		PolicyRows.ToImmutableDictionary(row => row.Operation);

	internal static ImmutableArray<EffectPolicyRow> Rows => PolicyRows;

	internal static bool TryGet(EffectOperationFamily operation, out EffectPolicyRow row)
	{
		return ByOperation.TryGetValue(operation, out row!);
	}

	internal static bool IsPermitted(EffectOperationFamily operation)
	{
		if (!Enum.IsDefined(operation) || !ByOperation.TryGetValue(operation, out var row))
		{
			return false;
		}

		return row.IsApproved;
	}

	internal static EffectOperationFamily Classify(MirInstruction instruction)
	{
		return instruction switch
		{
			MirInvoke or MirFunctionDelegate or MirDelegateInvoke => EffectOperationFamily.CallEffectsClassification,
			MirStageMove or MirBeginReplacement or MirDestroyOld => EffectOperationFamily.OwnerMoveEffect,
			_ => EffectOperationFamily.StorageFlow
		};
	}

	internal static EffectOperationFamily Classify(MirTerminator terminator)
	{
		return terminator switch
		{
			MirReturn => EffectOperationFamily.ExitProjection,
			_ => EffectOperationFamily.StorageFlow
		};
	}

	internal static bool IsClosed()
	{
		if (PolicyRows.IsDefaultOrEmpty || PolicyRows.Length != Enum.GetValues<EffectOperationFamily>().Length - 1)
		{
			return false;
		}

		foreach (var operation in Enum.GetValues<EffectOperationFamily>().Where(value => value != EffectOperationFamily.None))
		{
			if (!ByOperation.TryGetValue(operation, out var row) || row.Operation != operation || !row.IsClosed())
			{
				return false;
			}
		}

		return Rows.All(row => row.Operation != EffectOperationFamily.SharedBorrowEffect
			|| row.Gate == OwnershipPolicyGate.Shared
			&& !row.IsApproved
			&& row.Status == OwnershipPermissionStatus.Disabled);
	}

	private static ImmutableArray<EffectPolicyRow> Build()
	{
		return
		[
			Row(EffectOperationFamily.StorageFlow, OwnershipPolicyGate.Flow,
				EffectNormativeBasis.EffectDomain, "Effect domain and place flow contract",
				"storage move reads or writes the selected place without hidden side effects",
				"effect row remains confined to the declared storage transition",
				"unclassified storage effect cannot be admitted"),
			Row(EffectOperationFamily.CallEffectsClassification, OwnershipPolicyGate.Flow,
				EffectNormativeBasis.CallPreservation, "Call effect preservation contract",
				"selected callee has verified effects or remains an explicit opaque barrier",
				"caller preserves live owners not transferred to the selected callee",
				"opaque or changed call evidence cannot authorize owner discharge"),
			Row(EffectOperationFamily.OwnerMoveEffect, OwnershipPolicyGate.Flow,
				EffectNormativeBasis.EffectDomain, "Owner move and replacement effect contract",
				"staged source and destination state are part of the same transaction",
				"move publishes one effect on source unavailability and destination installation",
				"effect on an unverified or duplicate owner phase is rejected"),
			Row(EffectOperationFamily.CleanupElaboration, OwnershipPolicyGate.Ownership,
				EffectNormativeBasis.CleanupElaboration, "Cleanup elaboration elaboration contract",
				"elaboration follows the exact verified graph revision and body instance",
				"each exit cleanup obligation is recorded once in reverse lexical order",
				"stale or altered cleanup elaboration receipt is rejected"),
			Row(EffectOperationFamily.ExitProjection, OwnershipPolicyGate.Flow,
				EffectNormativeBasis.ExitProjection, "Exit cleanup projection contract",
				"terminal exit has explicit owner dispositions and matching cleanup obligations",
				"transfer and release sets are disjoint and every active owner is accounted for",
				"exit without complete owner projection is rejected"),
			Row(EffectOperationFamily.DeferredCleanup, OwnershipPolicyGate.Ownership,
				EffectNormativeBasis.DeferredDischarge, "Deferred effect discharge contract",
				"deferred action is active in its lexical region and has not discharged",
				"discharge occurs once at the registered lexical boundary",
				"duplicate or out-of-scope deferred discharge is rejected"),
			Row(EffectOperationFamily.DynamicIndexedLiveGuard, OwnershipPolicyGate.Flow,
				EffectNormativeBasis.DynamicLiveness, "Dynamic indexed liveness contract",
				"bounds guard precedes the liveness query on the same captured place",
				"live query transitions to the guarded access without evaluating payload",
				"unbounded or bypassed liveness query is rejected"),
			Row(EffectOperationFamily.SharedBorrowEffect, OwnershipPolicyGate.Shared,
				EffectNormativeBasis.SharedPolicy, "Separate shared borrowing effect seam",
				"shared effect policy is not activated by ordinary ownership or flow permissions",
				"row remains disabled and never consumes shared borrow effects",
				"shared borrowing effect request is blocked", active: false)
		];
	}

	private static EffectPolicyRow Row(
		EffectOperationFamily operation,
		OwnershipPolicyGate gate,
		EffectNormativeBasis basis,
		string normativeReference,
		string precondition,
		string transition,
		string diagnostic,
		bool active = true)
	{
		var status = active ? OwnershipPermissionStatus.Approved : OwnershipPermissionStatus.Disabled;
		return new EffectPolicyRow(operation, gate, status,
			basis, normativeReference, precondition, transition, diagnostic, active);
	}
}
