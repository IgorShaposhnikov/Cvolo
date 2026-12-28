using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Identity of one edge in an exact graph revision, scoped to its source
/// block and successor ordinal.
/// </summary>
internal readonly record struct MirEdgeId(MirGraphRevision Revision, MirBlockId Source, int Ordinal);

/// <summary>
/// A program point addresses one exact graph revision and either an
/// operation ordinal or an explicit edge identity.
/// </summary>
internal readonly record struct MirProgramPoint(MirGraphRevision Revision, MirBlockId Block, int? OperationOrdinal, MirEdgeId? Edge)
{
	/// <summary>
	/// Creates a program point addressing one operation inside a block.
	/// </summary>
	internal static MirProgramPoint Operation(MirBlockId block, int ordinal)
	{
		return new MirProgramPoint(block.Revision, block, ordinal, null);
	}

	/// <summary>
	/// Creates a program point addressing one explicit edge.
	/// </summary>
	internal static MirProgramPoint ForEdge(MirEdgeId edge)
	{
		return new MirProgramPoint(edge.Revision, edge.Source, null, edge);
	}

	/// <summary>
	/// Checks that the point belongs to the same revision as its block and
	/// carries exactly one of the operation ordinal or edge identity.
	/// </summary>
	internal bool IsClosed
	{
		get
		{
			if (Revision is null)
				return false;

			if (Block.Revision != Revision)
				return false;

			return OperationOrdinal is not null != (Edge is not null);
		}
	}
}

/// <summary>
/// Typed value table entry with its category and optional provenance operand.
/// </summary>
internal sealed record MirTypedValueEntry(MirValueId Id, TypeIdentity Type, MirProgramPoint DefinitionPoint,
	MirValueCategory Category, MirOperand? Provenance);

/// <summary>
/// Place table entry with its writability and initial storage state.
/// </summary>
internal sealed record MirPlaceEntry(MirPlaceId Id, TypeIdentity Type, MirProgramPoint DefinitionPoint,
	bool IsWritable, MirStorageState StorageState);

/// <summary>
/// Classification of one entry in the MIR typed value table.
/// </summary>
internal enum MirValueCategory
{
	/// <summary>
	/// The entry represents an ordinary SSA value.
	/// </summary>
	Value,

	/// <summary>
	/// The entry represents an addressable place.
	/// </summary>
	Place,

	/// <summary>
	/// The entry represents a formatting sink operation.
	/// </summary>
	FormatSink
}

/// <summary>
/// Storage allocation and initialization are distinct states; an allocated
/// region is never assumed initialized or live.
/// </summary>
internal enum MirAllocationState
{
	/// <summary>
	/// No storage region has been allocated yet.
	/// </summary>
	Unallocated,

	/// <summary>
	/// A storage region exists and has been allocated.
	/// </summary>
	Allocated
}

/// <summary>
/// Initialization and lifetime state of an allocated storage region.
/// </summary>
internal enum MirInitializationState
{
	/// <summary>
	/// The region exists but contains no initialized value.
	/// </summary>
	Uninitialized,

	/// <summary>
	/// The region contains a value that is initialized but not yet live.
	/// </summary>
	Initialized,

	/// <summary>
	/// The region contains a live value available for use.
	/// </summary>
	Live,

	/// <summary>
	/// The value has been moved out of the region.
	/// </summary>
	Moved,

	/// <summary>
	/// The value has been destroyed and the region is no longer live.
	/// </summary>
	Destroyed
}

/// <summary>
/// Combined allocation and initialization state of one storage region.
/// </summary>
internal readonly record struct MirStorageState(MirAllocationState Allocation, MirInitializationState Initialization);

/// <summary>
/// Pairing of one program point with its originating HIR source location.
/// </summary>
internal sealed record MirSourceOrigin(MirProgramPoint Point, Cvolo.Analysis.HIR.HirOrigin Origin);
