using System.Collections.Immutable;
using Cvolo.Analysis.MIR;

namespace Cvolo.Analysis.Ownership;

/// <summary>
/// Independent authorization gates for ownership, dataflow, copy and shared
/// borrowing decisions. The shared gate remains separate from every active
/// gate and cannot be enabled through an ownership or flow permission.
/// </summary>
internal enum OwnershipPolicyGate
{
	/// <summary>
	/// Gate for ownership transfer and destruction permissions.
	/// </summary>
	Ownership,

	/// <summary>
	/// Gate for flow-sensitive move and replacement ordering permissions.
	/// </summary>
	Flow,

	/// <summary>
	/// Gate for read and write borrow discipline permissions.
	/// </summary>
	Copy,

	/// <summary>
	/// Separate gate for shared borrowing that remains disabled until admitted.
	/// </summary>
	Shared
}

/// <summary>
/// Closed operation families recognized by the place and ownership policy.
/// </summary>
internal enum OwnershipOperationFamily
{
	/// <summary>
	/// No ownership operation family; used as the absent policy value.
	/// </summary>
	None = 0,

	/// <summary>
	/// Ordinary place formation over existing local or field storage.
	/// </summary>
	PlaceStorage,

	/// <summary>
	/// Field projection from an aggregate receiver place.
	/// </summary>
	PlaceFieldProjection,

	/// <summary>
	/// Dynamic or fixed index projection into an array or indexed owner.
	/// </summary>
	PlaceIndexProjection,

	/// <summary>
	/// Reservation and acquisition of a heap backing owner.
	/// </summary>
	HeapOwnerAcquisition,

	/// <summary>
	/// Staging a whole live owner for a move.
	/// </summary>
	OwnerStageMove,

	/// <summary>
	/// Replacing a destination owner through ordered destroy and install phases.
	/// </summary>
	OwnerReplacement,

	/// <summary>
	/// Destroying or releasing an owner and its backing storage.
	/// </summary>
	OwnerDestruction,

	/// <summary>
	/// Transferring a returned owner through the callable return edge.
	/// </summary>
	OwnerReturnTransfer,

	/// <summary>
	/// Transferring an owner to a resolved callee.
	/// </summary>
	OwnerCallTransfer,

	/// <summary>
	/// Deferring owner cleanup until lexical scope exit.
	/// </summary>
	OwnerDeferredCleanup,

	/// <summary>
	/// Joining conditional owner alternatives with a guarded exit cleanup program.
	/// </summary>
	ConditionalOwnerJoin,

	/// <summary>
	/// Reading through a borrowed place without transferring ownership.
	/// </summary>
	BorrowRead,

	/// <summary>
	/// Writing through a mutable borrowed place without transferring ownership.
	/// </summary>
	BorrowWrite,

	/// <summary>
	/// Shared borrowing operations that remain separately gated and disabled.
	/// </summary>
	SharedBorrow
}

/// <summary>
/// Admission state of one policy row. Only an active approved row permits an
/// operation; disabled and blocked rows are explicit hard blocks.
/// </summary>
internal enum OwnershipPermissionStatus
{
	/// <summary>
	/// The row authorizes the operation when its active flag is set.
	/// </summary>
	Approved,

	/// <summary>
	/// The operation is intentionally disabled under the current policy.
	/// </summary>
	Disabled,

	/// <summary>
	/// The operation is explicitly blocked as disallowed.
	/// </summary>
	Blocked
}

/// <summary>
/// Normative source family for an ownership rule. These values identify the
/// rule category without coupling source code to roadmap identifiers.
/// </summary>
internal enum OwnershipNormativeBasis
{
	/// <summary>
	/// No normative basis; used as the absent policy value.
	/// </summary>
	None = 0,

	/// <summary>
	/// Rule derived from stable place identity and storage contracts.
	/// </summary>
	PlaceIdentity,

	/// <summary>
	/// Rule derived from projection and writable place contracts.
	/// </summary>
	PlaceContract,

	/// <summary>
	/// Rule derived from ownership state transition ordering.
	/// </summary>
	OwnershipTransition,

	/// <summary>
	/// Rule derived from runtime indexed owner eligibility and liveness.
	/// </summary>
	DynamicIndexedOwner,

	/// <summary>
	/// Rule derived from cleanup projection and discharge order.
	/// </summary>
	CleanupProjection,

	/// <summary>
	/// Rule derived from borrow read and write copy discipline.
	/// </summary>
	CopyDiscipline,

	/// <summary>
	/// Rule derived from the separate shared borrowing policy seam.
	/// </summary>
	SharedPolicy
}

/// <summary>
/// One closed permission row for an ownership operation family. Every field
/// carries concrete source, precondition, transition and diagnostic evidence.
/// </summary>
internal sealed record OwnershipPolicyRow(
	OwnershipOperationFamily Operation,
	OwnershipPolicyGate Gate,
	OwnershipPermissionStatus Status,
	OwnershipNormativeBasis Basis,
	string NormativeReference,
	string Precondition,
	string Transition,
	string Diagnostic,
	bool Active)
{
	/// <summary>
	/// Indicates whether the row is active and approved to permit its operation.
	/// </summary>
	internal bool IsApproved
	{
		get => Active && Status == OwnershipPermissionStatus.Approved;
	}

	/// <summary>
	/// Checks that every field of the row carries a valid closed policy value and evidence string.
	/// </summary>
	internal bool IsClosed()
	{
		if (Operation == OwnershipOperationFamily.None)
			return false;

		if (!Enum.IsDefined(Operation))
			return false;

		if (!Enum.IsDefined(Gate))
			return false;

		if (!Enum.IsDefined(Status))
			return false;

		if (Basis == OwnershipNormativeBasis.None)
			return false;

		if (!Enum.IsDefined(Basis))
			return false;

		if (string.IsNullOrWhiteSpace(NormativeReference))
			return false;

		if (string.IsNullOrWhiteSpace(Precondition))
			return false;

		if (string.IsNullOrWhiteSpace(Transition))
			return false;

		if (string.IsNullOrWhiteSpace(Diagnostic))
			return false;

		if (Status == OwnershipPermissionStatus.Approved && !Active)
			return false;

		return true;
	}
}

/// <summary>
/// Authoritative ownership permission table for place formation, owner moves,
/// replacement, cleanup and borrowing. Unknown operations, unresolved rows and
/// the separate shared-borrowing seam are never admitted by default.
/// </summary>
internal static class OwnershipPolicyTable
{
	/// <summary>
	/// Immutable rows that define the closed ownership policy.
	/// </summary>
	private static readonly ImmutableArray<OwnershipPolicyRow> _policyRows = Build();

	/// <summary>
	/// Policy rows indexed by their ownership operation family.
	/// </summary>
	private static readonly ImmutableDictionary<OwnershipOperationFamily, OwnershipPolicyRow> _byOperation =
		_policyRows.ToImmutableDictionary(row => row.Operation);

	/// <summary>
	/// All closed policy rows in their declared order.
	/// </summary>
	internal static ImmutableArray<OwnershipPolicyRow> Rows
	{
		get => _policyRows;
	}

	/// <summary>
	/// Looks up the policy row for an ownership operation family.
	/// </summary>
	internal static bool TryGet(OwnershipOperationFamily operation, out OwnershipPolicyRow row)
	{
		return _byOperation.TryGetValue(operation, out row!);
	}

	/// <summary>
	/// Checks whether an operation family has an active approved policy row.
	/// </summary>
	internal static bool IsPermitted(OwnershipOperationFamily operation)
	{
		if (!Enum.IsDefined(operation) || !_byOperation.TryGetValue(operation, out var row))
		{
			return false;
		}

		return row.IsApproved;
	}

	/// <summary>
	/// Classifies an instruction into its closed ownership operation family.
	/// </summary>
	internal static OwnershipOperationFamily Classify(MirInstruction instruction)
	{
		return instruction switch
		{
			MirHeapReserve => OwnershipOperationFamily.HeapOwnerAcquisition,
			MirStageMove => OwnershipOperationFamily.OwnerStageMove,
			MirBeginReplacement => OwnershipOperationFamily.OwnerReplacement,
			MirDestroyOld or MirDiscardOwner => OwnershipOperationFamily.OwnerDestruction,
			MirInvoke => OwnershipOperationFamily.OwnerCallTransfer,
			MirFieldAddress => OwnershipOperationFamily.PlaceFieldProjection,
			MirIndexAddress => OwnershipOperationFamily.PlaceIndexProjection,
			_ => OwnershipOperationFamily.PlaceStorage
		};
	}

	/// <summary>
	/// Classifies a terminator into its closed ownership operation family.
	/// </summary>
	internal static OwnershipOperationFamily Classify(MirTerminator terminator)
	{
		return terminator switch
		{
			MirReturn => OwnershipOperationFamily.OwnerReturnTransfer,
			_ => OwnershipOperationFamily.PlaceStorage
		};
	}

	/// <summary>
	/// Verifies that every operation family has exactly one closed row and that shared borrowing remains disabled.
	/// </summary>
	internal static bool IsClosed()
	{
		if (_policyRows.IsDefaultOrEmpty || _policyRows.Length != Enum.GetValues<OwnershipOperationFamily>().Length - 1)
		{
			return false;
		}

		foreach (var operation in Enum.GetValues<OwnershipOperationFamily>())
		{
			if (operation == OwnershipOperationFamily.None)
			{
				continue;
			}

			if (!_byOperation.TryGetValue(operation, out var row))
			{
				return false;
			}

			if (row.Operation != operation)
			{
				return false;
			}

			if (!row.IsClosed())
			{
				return false;
			}
		}

		return _policyRows.All(IsRetainedSharedBorrowRow);
	}

	/// <summary>
	/// Checks that a shared-borrow row stays disabled behind its separate gate while all other rows pass.
	/// </summary>
	private static bool IsRetainedSharedBorrowRow(OwnershipPolicyRow row)
	{
		if (row.Operation != OwnershipOperationFamily.SharedBorrow)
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
	/// Builds the normative policy table whose rows define every ownership operation family.
	/// </summary>
	private static ImmutableArray<OwnershipPolicyRow> Build()
	{
		return
		[
			Row(OwnershipOperationFamily.PlaceStorage, OwnershipPolicyGate.Ownership,
				OwnershipNormativeBasis.PlaceIdentity, "Place identity and storage contract",
				"current local or field storage exists with a distinct place identity",
				"storage remains available for its lexical lifetime",
				"non-storage or unavailable place cannot be addressed"),
			Row(OwnershipOperationFamily.PlaceFieldProjection, OwnershipPolicyGate.Ownership,
				OwnershipNormativeBasis.PlaceContract, "Place projection and writable contract",
				"selected field belongs to the aggregate receiver and is writable when stored",
				"projection preserves receiver identity and field ordinal",
				"foreign or unavailable field cannot be projected"),
			Row(OwnershipOperationFamily.PlaceIndexProjection, OwnershipPolicyGate.Flow,
				OwnershipNormativeBasis.DynamicIndexedOwner, "Dynamic indexed owner contract",
				"index and extent are evaluated once and bounds are checked before payload access",
				"liveness query guards the selected live slot without reading its payload",
				"out-of-range or unavailable indexed owner cannot be accessed"),
			Row(OwnershipOperationFamily.HeapOwnerAcquisition, OwnershipPolicyGate.Ownership,
				OwnershipNormativeBasis.OwnershipTransition, "Reservation and heap owner acquisition contract",
				"reservation publishes the acquired backing before any release is authorized",
				"declaration records one live backing reservation owned by the local",
				"unpublished reservation cannot be released as a live owner"),
			Row(OwnershipOperationFamily.OwnerStageMove, OwnershipPolicyGate.Flow,
				OwnershipNormativeBasis.OwnershipTransition, "Owner move staging contract",
				"source place holds a whole live owner and is not the replacement destination",
				"source becomes unavailable and destination or join receives the staged value",
				"moving an unowned, overlapping or non-live place is rejected"),
			Row(OwnershipOperationFamily.OwnerReplacement, OwnershipPolicyGate.Flow,
				OwnershipNormativeBasis.OwnershipTransition, "Replacement phase order contract",
				"destination state and cleanup plan are selected before staged installation",
				"destroy old, install staged and publish phases occur once in order",
				"replacement without complete previous-state cleanup is rejected"),
			Row(OwnershipOperationFamily.OwnerDestruction, OwnershipPolicyGate.Ownership,
				OwnershipNormativeBasis.CleanupProjection, "Owner destruction and cleanup contract",
				"owner is live or has a reserved backing requiring lexical release",
				"destructor runs before backing release and each owner is discharged once",
				"destroying a transferred, unknown or duplicate owner is rejected"),
			Row(OwnershipOperationFamily.OwnerReturnTransfer, OwnershipPolicyGate.Flow,
				OwnershipNormativeBasis.OwnershipTransition, "Return owner transfer contract",
				"returned owner is staged and unrelated live owners retain release obligations",
				"returned backing transfers through the edge while unrelated owners release locally",
				"function-level hints cannot suppress an unrelated owner release"),
			Row(OwnershipOperationFamily.OwnerCallTransfer, OwnershipPolicyGate.Flow,
				OwnershipNormativeBasis.CleanupProjection, "Call and callback owner transfer contract",
				"selected target signature and argument mode authorize the transfer",
				"staged owner moves to the callee obligation and caller retains unrelated owners",
				"unverified or opaque target cannot authorize owner transfer"),
			Row(OwnershipOperationFamily.OwnerDeferredCleanup, OwnershipPolicyGate.Ownership,
				OwnershipNormativeBasis.CleanupProjection, "Deferred and nested cleanup contract",
				"defer frame is registered in lexical order with its selected owner",
				"nested deferred owners release in reverse registration order at scope exit",
				"unregistered or already discharged deferred owner cannot release again"),
			Row(OwnershipOperationFamily.ConditionalOwnerJoin, OwnershipPolicyGate.Flow,
				OwnershipNormativeBasis.OwnershipTransition, "Conditional owner join contract",
				"each incoming edge supplies one staged alternative with its actual owner state",
				"join parameter consumes the alternative and preserves guarded exit cleanup",
				"missing or mismatched edge alternatives cannot publish a join owner"),
			Row(OwnershipOperationFamily.BorrowRead, OwnershipPolicyGate.Copy,
				OwnershipNormativeBasis.CopyDiscipline, "Borrowed read and copy discipline",
				"borrowed place is live and readable through its declared access mode",
				"read borrows the referent without acquiring or releasing ownership",
				"reading an unavailable owner through copy is rejected"),
			Row(OwnershipOperationFamily.BorrowWrite, OwnershipPolicyGate.Copy,
				OwnershipNormativeBasis.CopyDiscipline, "Mutable borrow write discipline",
				"borrowed place is live, writable and exclusively accessed in its lexical region",
				"write mutates the referent while ownership remains with the original owner",
				"writing a read-only or escaped borrow is rejected"),
			Row(OwnershipOperationFamily.SharedBorrow, OwnershipPolicyGate.Shared,
				OwnershipNormativeBasis.SharedPolicy, "Separate shared borrowing permission seam",
				"shared borrowing policy is not activated by any ownership or flow permission",
				"row remains disabled and cannot authorize shared refvar or shared borrow operations",
				"shared borrowing request is blocked until a separate policy is admitted", active: false)
		];
	}

	/// <summary>
	/// Creates a policy row whose status is approved when active and disabled otherwise.
	/// </summary>
	private static OwnershipPolicyRow Row(
		OwnershipOperationFamily operation,
		OwnershipPolicyGate gate,
		OwnershipNormativeBasis basis,
		string normativeReference,
		string precondition,
		string transition,
		string diagnostic,
		bool active = true)
	{
		var status = active ? OwnershipPermissionStatus.Approved : OwnershipPermissionStatus.Disabled;

		return new OwnershipPolicyRow(operation, gate, status,
			basis, normativeReference, precondition, transition, diagnostic, active);
	}
}
