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
	Ownership,
	Flow,
	Copy,
	Shared
}

/// <summary>
/// Closed operation families recognized by the place and ownership policy.
/// </summary>
internal enum OwnershipOperationFamily
{
	None = 0,
	PlaceStorage,
	PlaceFieldProjection,
	PlaceIndexProjection,
	HeapOwnerAcquisition,
	OwnerStageMove,
	OwnerReplacement,
	OwnerDestruction,
	OwnerReturnTransfer,
	OwnerCallTransfer,
	OwnerDeferredCleanup,
	ConditionalOwnerJoin,
	BorrowRead,
	BorrowWrite,
	SharedBorrow
}

/// <summary>
/// Admission state of one policy row. Only an active approved row permits an
/// operation; disabled and blocked rows are explicit hard blocks.
/// </summary>
internal enum OwnershipPermissionStatus
{
	Approved,
	Disabled,
	Blocked
}

/// <summary>
/// Normative source family for an ownership rule. These values identify the
/// rule category without coupling source code to roadmap identifiers.
/// </summary>
internal enum OwnershipNormativeBasis
{
	None = 0,
	PlaceIdentity,
	PlaceContract,
	OwnershipTransition,
	DynamicIndexedOwner,
	CleanupProjection,
	CopyDiscipline,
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
	internal bool IsApproved => Active && Status == OwnershipPermissionStatus.Approved;

	internal bool IsClosed()
	{
		return Operation != OwnershipOperationFamily.None
			&& Enum.IsDefined(Operation)
			&& Enum.IsDefined(Gate)
			&& Enum.IsDefined(Status)
			&& Basis != OwnershipNormativeBasis.None
			&& Enum.IsDefined(Basis)
			&& !string.IsNullOrWhiteSpace(NormativeReference)
			&& !string.IsNullOrWhiteSpace(Precondition)
			&& !string.IsNullOrWhiteSpace(Transition)
			&& !string.IsNullOrWhiteSpace(Diagnostic)
			&& (Status != OwnershipPermissionStatus.Approved || Active);
	}
}

/// <summary>
/// Authoritative ownership permission table for place formation, owner moves,
/// replacement, cleanup and borrowing. Unknown operations, unresolved rows and
/// the separate shared-borrowing seam are never admitted by default.
/// </summary>
internal static class OwnershipPolicyTable
{
	private static readonly ImmutableArray<OwnershipPolicyRow> PolicyRows = Build();
	private static readonly ImmutableDictionary<OwnershipOperationFamily, OwnershipPolicyRow> ByOperation =
		PolicyRows.ToImmutableDictionary(row => row.Operation);

	internal static ImmutableArray<OwnershipPolicyRow> Rows => PolicyRows;

	internal static bool TryGet(OwnershipOperationFamily operation, out OwnershipPolicyRow row)
	{
		return ByOperation.TryGetValue(operation, out row!);
	}

	internal static bool IsPermitted(OwnershipOperationFamily operation)
	{
		if (!Enum.IsDefined(operation) || !ByOperation.TryGetValue(operation, out var row))
		{
			return false;
		}

		return row.IsApproved;
	}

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

	internal static OwnershipOperationFamily Classify(MirTerminator terminator)
	{
		return terminator switch
		{
			MirReturn => OwnershipOperationFamily.OwnerReturnTransfer,
			_ => OwnershipOperationFamily.PlaceStorage
		};
	}

	internal static bool IsClosed()
	{
		if (PolicyRows.IsDefaultOrEmpty || PolicyRows.Length != Enum.GetValues<OwnershipOperationFamily>().Length - 1)
		{
			return false;
		}

		foreach (var operation in Enum.GetValues<OwnershipOperationFamily>().Where(value => value != OwnershipOperationFamily.None))
		{
			if (!ByOperation.TryGetValue(operation, out var row) || row.Operation != operation || !row.IsClosed())
			{
				return false;
			}
		}

		return Rows.All(row => row.Operation != OwnershipOperationFamily.SharedBorrow
			|| row.Gate == OwnershipPolicyGate.Shared
			&& !row.IsApproved
			&& row.Status == OwnershipPermissionStatus.Disabled);
	}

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
