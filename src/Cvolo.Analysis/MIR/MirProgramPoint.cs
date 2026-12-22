using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// A program point addresses one exact graph revision and either an
/// operation ordinal or an explicit edge identity.
/// </summary>
internal readonly record struct MirEdgeId(MirGraphRevision Revision, MirBlockId Source, int Ordinal);

internal readonly record struct MirProgramPoint(MirGraphRevision Revision, MirBlockId Block, int? OperationOrdinal, MirEdgeId? Edge)
{
	internal static MirProgramPoint Operation(MirBlockId block, int ordinal)
	{
		return new MirProgramPoint(block.Revision, block, ordinal, null);
	}

	internal static MirProgramPoint ForEdge(MirEdgeId edge)
	{
		return new MirProgramPoint(edge.Revision, edge.Source, null, edge);
	}

	internal bool IsClosed => Revision is not null && Block.Revision == Revision && OperationOrdinal is not null != (Edge is not null);
}

internal sealed record MirTypedValueEntry(MirValueId Id, TypeIdentity Type, MirProgramPoint DefinitionPoint,
	MirValueCategory Category, MirOperand? Provenance);

internal sealed record MirPlaceEntry(MirPlaceId Id, TypeIdentity Type, MirProgramPoint DefinitionPoint,
	bool IsWritable, MirStorageState StorageState);

internal enum MirValueCategory
{
	Value,
	Place,
	FormatSink
}

/// <summary>
/// Storage allocation and initialization are distinct states; an allocated
/// region is never assumed initialized or live.
/// </summary>
internal enum MirAllocationState
{
	Unallocated,
	Allocated
}

internal enum MirInitializationState
{
	Uninitialized,
	Initialized,
	Live,
	Moved,
	Destroyed
}

internal readonly record struct MirStorageState(MirAllocationState Allocation, MirInitializationState Initialization);

internal sealed record MirSourceOrigin(MirProgramPoint Point, Cvolo.Analysis.HIR.HirOrigin Origin);
