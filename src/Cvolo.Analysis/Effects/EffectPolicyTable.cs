using System.Collections.Immutable;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Ownership;

namespace Cvolo.Analysis.Effects;

/// <summary>
/// Closed operation families recognized by the effect policy.
/// </summary>
internal enum EffectOperationFamily
{
	/// <summary>
	/// No operation family is assigned.
	/// </summary>
	None = 0,

	/// <summary>
	/// Storage moves and place flow operations.
	/// </summary>
	StorageFlow,

	/// <summary>
	/// Calls whose effects require classification against preserved owners.
	/// </summary>
	CallEffectsClassification,

	/// <summary>
	/// Owner moves, staged replacements and destruction of old values.
	/// </summary>
	OwnerMoveEffect,

	/// <summary>
	/// Cleanup obligations elaborated for verified exit paths.
	/// </summary>
	CleanupElaboration,

	/// <summary>
	/// Exit projections with explicit owner dispositions and cleanup obligations.
	/// </summary>
	ExitProjection,

	/// <summary>
	/// Deferred cleanup discharged at a registered lexical boundary.
	/// </summary>
	DeferredCleanup,

	/// <summary>
	/// Dynamic indexed liveness queries guarded by a bounds check.
	/// </summary>
	DynamicIndexedLiveGuard,

	/// <summary>
	/// Shared borrowing effects kept behind a separate inactive seam.
	/// </summary>
	SharedBorrowEffect
}

/// <summary>
/// Normative source family for an effect authorization row.
/// </summary>
internal enum EffectNormativeBasis
{
	/// <summary>
	/// No normative basis is assigned.
	/// </summary>
	None = 0,

	/// <summary>
	/// The row is grounded in the effect domain and place flow contract.
	/// </summary>
	EffectDomain,

	/// <summary>
	/// The row is grounded in call effect preservation.
	/// </summary>
	CallPreservation,

	/// <summary>
	/// The row is grounded in cleanup elaboration rules.
	/// </summary>
	CleanupElaboration,

	/// <summary>
	/// The row is grounded in exit cleanup projection rules.
	/// </summary>
	ExitProjection,

	/// <summary>
	/// The row is grounded in deferred discharge rules.
	/// </summary>
	DeferredDischarge,

	/// <summary>
	/// The row is grounded in dynamic liveness rules.
	/// </summary>
	DynamicLiveness,

	/// <summary>
	/// The row is grounded in the separate shared borrowing policy.
	/// </summary>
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

	/// <summary>
	/// Checks that the policy row carries defined enums, complete text and a
	/// consistent approved status.
	/// </summary>
	/// <returns>
	/// <see langword="true"/> when every required policy field is closed and the
	/// approved status is consistent with the active flag.
	/// </returns>
	internal bool IsClosed()
	{
		if (Operation == EffectOperationFamily.None || !Enum.IsDefined(Operation))
		{
			return false;
		}

		if (!Enum.IsDefined(Gate))
		{
			return false;
		}

		if (!Enum.IsDefined(Status))
		{
			return false;
		}

		if (Basis == EffectNormativeBasis.None || !Enum.IsDefined(Basis))
		{
			return false;
		}

		if (string.IsNullOrWhiteSpace(NormativeReference))
		{
			return false;
		}

		if (string.IsNullOrWhiteSpace(Precondition))
		{
			return false;
		}

		if (string.IsNullOrWhiteSpace(Transition))
		{
			return false;
		}

		if (string.IsNullOrWhiteSpace(Diagnostic))
		{
			return false;
		}

		if (Status == OwnershipPermissionStatus.Approved && !Active)
		{
			return false;
		}

		return true;
	}
}

/// <summary>
/// Authoritative effect permission table consumed by the same MIR policy
/// verifier as ownership. Missing, disabled or unknown effect permissions are
/// hard blocks rather than inferred allowances.
/// </summary>
internal static class EffectPolicyTable
{
	private static readonly ImmutableArray<EffectPolicyRow> _policyRows = Build();
	private static readonly ImmutableDictionary<EffectOperationFamily, EffectPolicyRow> _byOperation =
		_policyRows.ToImmutableDictionary(row => row.Operation);

	internal static ImmutableArray<EffectPolicyRow> Rows
	{
		get => _policyRows;
	}

	/// <summary>
	/// Looks up the policy row for an operation family.
	/// </summary>
	/// <param name="operation">
	/// The operation family to resolve.
	/// </param>
	/// <param name="row">
	/// Receives the matching row when the operation family is known.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when a row exists for the operation family.
	/// </returns>
	internal static bool TryGet(EffectOperationFamily operation, out EffectPolicyRow row)
	{
		return _byOperation.TryGetValue(operation, out row!);
	}

	/// <summary>
	/// Checks whether an operation family is defined and approved by the table.
	/// </summary>
	/// <param name="operation">
	/// The operation family to evaluate.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the operation is defined and its row is approved.
	/// </returns>
	internal static bool IsPermitted(EffectOperationFamily operation)
	{
		if (!Enum.IsDefined(operation) || !_byOperation.TryGetValue(operation, out var row))
		{
			return false;
		}

		return row.IsApproved;
	}

	/// <summary>
	/// Classifies one MIR instruction into its effect policy operation family.
	/// </summary>
	/// <param name="instruction">
	/// The instruction to classify; read but not mutated.
	/// </param>
	/// <returns>
	/// The policy operation family covering the instruction.
	/// </returns>
	internal static EffectOperationFamily Classify(MirInstruction instruction)
	{
		return instruction switch
		{
			MirInvoke or MirFunctionDelegate or MirDelegateInvoke => EffectOperationFamily.CallEffectsClassification,
			MirStageMove or MirBeginReplacement or MirDestroyOld => EffectOperationFamily.OwnerMoveEffect,
			_ => EffectOperationFamily.StorageFlow
		};
	}

	/// <summary>
	/// Classifies one MIR terminator into its effect policy operation family.
	/// </summary>
	/// <param name="terminator">
	/// The terminator to classify; read but not mutated.
	/// </param>
	/// <returns>
	/// The policy operation family covering the terminator.
	/// </returns>
	internal static EffectOperationFamily Classify(MirTerminator terminator)
	{
		return terminator switch
		{
			MirReturn => EffectOperationFamily.ExitProjection,
			_ => EffectOperationFamily.StorageFlow
		};
	}

	/// <summary>
	/// Checks that the policy table covers every defined operation family with
	/// closed rows and keeps the shared borrowing row inactive.
	/// </summary>
	/// <returns>
	/// <see langword="true"/> when the table is complete and consistent.
	/// </returns>
	internal static bool IsClosed()
	{
		if (_policyRows.IsDefaultOrEmpty || _policyRows.Length != Enum.GetValues<EffectOperationFamily>().Length - 1)
		{
			return false;
		}

		foreach (var operation in Enum.GetValues<EffectOperationFamily>().Where(value => value != EffectOperationFamily.None))
		{
			if (!_byOperation.TryGetValue(operation, out var row) || row.Operation != operation || !row.IsClosed())
			{
				return false;
			}
		}

		return _policyRows.All(IsInactiveSharedBorrowRow);
	}

	/// <summary>
	/// Builds the immutable policy rows consumed by the effect verifier.
	/// </summary>
	/// <returns>
	/// The complete ordered set of policy rows.
	/// </returns>
	private static ImmutableArray<EffectPolicyRow> Build()
	{
		return
		[
			Row(
				EffectOperationFamily.StorageFlow,
				OwnershipPolicyGate.Flow,
				EffectNormativeBasis.EffectDomain,
				"Effect domain and place flow contract",
				"storage move reads or writes the selected place without hidden side effects",
				"effect row remains confined to the declared storage transition",
				"unclassified storage effect cannot be admitted"),
			Row(
				EffectOperationFamily.CallEffectsClassification,
				OwnershipPolicyGate.Flow,
				EffectNormativeBasis.CallPreservation,
				"Call effect preservation contract",
				"selected callee has verified effects or remains an explicit opaque barrier",
				"caller preserves live owners not transferred to the selected callee",
				"opaque or changed call evidence cannot authorize owner discharge"),
			Row(
				EffectOperationFamily.OwnerMoveEffect,
				OwnershipPolicyGate.Flow,
				EffectNormativeBasis.EffectDomain,
				"Owner move and replacement effect contract",
				"staged source and destination state are part of the same transaction",
				"move publishes one effect on source unavailability and destination installation",
				"effect on an unverified or duplicate owner phase is rejected"),
			Row(
				EffectOperationFamily.CleanupElaboration,
				OwnershipPolicyGate.Ownership,
				EffectNormativeBasis.CleanupElaboration,
				"Cleanup elaboration elaboration contract",
				"elaboration follows the exact verified graph revision and body instance",
				"each exit cleanup obligation is recorded once in reverse lexical order",
				"stale or altered cleanup elaboration receipt is rejected"),
			Row(
				EffectOperationFamily.ExitProjection,
				OwnershipPolicyGate.Flow,
				EffectNormativeBasis.ExitProjection,
				"Exit cleanup projection contract",
				"terminal exit has explicit owner dispositions and matching cleanup obligations",
				"transfer and release sets are disjoint and every active owner is accounted for",
				"exit without complete owner projection is rejected"),
			Row(
				EffectOperationFamily.DeferredCleanup,
				OwnershipPolicyGate.Ownership,
				EffectNormativeBasis.DeferredDischarge,
				"Deferred effect discharge contract",
				"deferred action is active in its lexical region and has not discharged",
				"discharge occurs once at the registered lexical boundary",
				"duplicate or out-of-scope deferred discharge is rejected"),
			Row(
				EffectOperationFamily.DynamicIndexedLiveGuard,
				OwnershipPolicyGate.Flow,
				EffectNormativeBasis.DynamicLiveness,
				"Dynamic indexed liveness contract",
				"bounds guard precedes the liveness query on the same captured place",
				"live query transitions to the guarded access without evaluating payload",
				"unbounded or bypassed liveness query is rejected"),
			Row(
				EffectOperationFamily.SharedBorrowEffect,
				OwnershipPolicyGate.Shared,
				EffectNormativeBasis.SharedPolicy,
				"Separate shared borrowing effect seam",
				"shared effect policy is not activated by ordinary ownership or flow permissions",
				"row remains disabled and never consumes shared borrow effects",
				"shared borrowing effect request is blocked",
				active: false)
		];
	}

	/// <summary>
	/// Checks that one row keeps the shared borrowing policy inactive.
	/// </summary>
	/// <param name="row">
	/// The policy row to evaluate; read but not mutated.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when a non-shared row is unrestricted or a shared
	/// row remains disabled and unapproved.
	/// </returns>
	private static bool IsInactiveSharedBorrowRow(EffectPolicyRow row)
	{
		if (row.Operation != EffectOperationFamily.SharedBorrowEffect)
		{
			return true;
		}

		if (row.Gate != OwnershipPolicyGate.Shared)
		{
			return false;
		}

		if (row.IsApproved)
		{
			return false;
		}

		return row.Status == OwnershipPermissionStatus.Disabled;
	}

	/// <summary>
	/// Creates one active or disabled policy row with the derived permission status.
	/// </summary>
	/// <param name="operation">
	/// The operation family covered by the row.
	/// </param>
	/// <param name="gate">
	/// The ownership policy gate that owns the row.
	/// </param>
	/// <param name="basis">
	/// The normative source that grounds the row.
	/// </param>
	/// <param name="normativeReference">
	/// The normative contract reference for the row.
	/// </param>
	/// <param name="precondition">
	/// The precondition required before the operation may proceed.
	/// </param>
	/// <param name="transition">
	/// The effect transition published by the row.
	/// </param>
	/// <param name="diagnostic">
	/// The hard-block diagnostic used when the row rejects an operation.
	/// </param>
	/// <param name="active">
	/// Whether the row is active; inactive rows are always disabled.
	/// </param>
	/// <returns>
	/// The constructed policy row with its derived status.
	/// </returns>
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

		return new EffectPolicyRow(
			operation,
			gate,
			status,
			basis,
			normativeReference,
			precondition,
			transition,
			diagnostic,
			active);
	}
}
