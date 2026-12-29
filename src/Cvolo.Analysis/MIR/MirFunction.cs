using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Lifecycle state of one immutable MIR graph publication.
/// </summary>
internal enum MirGraphState
{
	/// <summary>
	/// The graph has been constructed but not yet structurally verified.
	/// </summary>
	Built,

	/// <summary>
	/// The graph passed structural verification.
	/// </summary>
	StructurallyValid,

	/// <summary>
	/// The graph completed semantic flow analysis.
	/// </summary>
	Analyzed,

	/// <summary>
	/// Cleanup routes were elaborated for the graph.
	/// </summary>
	CleanupElaborated,

	/// <summary>
	/// The graph passed all admission checks and may be emitted.
	/// </summary>
	Verified
}

/// <summary>
/// Publication identity of one immutable MIR graph for one exact HIR body
/// instance and revision.
/// </summary>
internal sealed record MirBodyInstanceId(HirBodyInstanceId Source, MirGraphRevision Revision);

/// <summary>
/// Exact resolution and substitution environment inherited from the bound
/// HIR body without synthesizing a missing environment.
/// </summary>
internal sealed record MirEnvironmentId(HirEnvironmentId Source);

/// <summary>
/// Normative §9 MIR function envelope with deterministic value, place,
/// edge and obligation tables and an explicit graph lifecycle state.
/// Tables are derived only from the frozen body; no placeholder identity
/// or default table entry is synthesized.
/// </summary>
internal sealed record MirFunction(
	MirBodyInstanceId BodyInstanceId,
	MirGraphRevision GraphRevision,
	HirSignature Signature,
	MirBlockId EntryBlock,
	ImmutableArray<HirLocal> Locals,
	ImmutableArray<MirTypedValueEntry> TypedValueTable,
	ImmutableArray<MirPlaceEntry> PlaceTable,
	ImmutableArray<MirScope> ScopeTable,
	ImmutableArray<MirBlock> Blocks,
	MirEdgeTable EdgeTable,
	ImmutableArray<MirSourceOrigin> Origins,
	MirObligationTable ObligationTable,
	MirGraphState GraphState)
{
	/// <summary>
	/// Publishes the value, place, origin, edge, and obligation tables for one
	/// verified body publication, or returns no function when the body is not
	/// publishable.
	/// </summary>
	internal static MirFunction? Create(MirBody body)
	{
		if (body.BodyInstanceId is not { } instance)
			return null;

		if (instance.Revision != body.Revision)
			return null;

		if (body.GraphState == MirGraphState.Built)
			return null;

		var values = ImmutableArray.CreateBuilder<MirTypedValueEntry>();
		var places = ImmutableArray.CreateBuilder<MirPlaceEntry>();
		var origins = ImmutableArray.CreateBuilder<MirSourceOrigin>();

		foreach (var block in body.Blocks.OrderBy(block => block.Id.Ordinal))
		{
			for (var ordinal = 0; ordinal < block.Instructions.Length; ordinal++)
			{
				var instruction = block.Instructions[ordinal];
				var point = MirProgramPoint.Operation(block.Id, ordinal);
				origins.Add(new MirSourceOrigin(point, instruction.Origin));

				if (instruction is MirValueInstruction value)
				{
					values.Add(new MirTypedValueEntry(
						new MirValueId(block.Id, ordinal),
						value.Type,
						point,
						MirValueCategory.Value,
						null));
				}
				else if (instruction is MirPlaceInstruction place)
				{
					places.Add(new MirPlaceEntry(
						new MirPlaceId(block.Id, ordinal),
						place.Type,
						point,
						place.IsWritable,
						new MirStorageState(MirAllocationState.Allocated, MirInitializationState.Uninitialized)));
				}
				else if (instruction is MirFormatSink)
				{
					values.Add(new MirTypedValueEntry(
						new MirValueId(block.Id, ordinal),
						TypeSymbol.Void.Identity,
						point,
						MirValueCategory.FormatSink,
						null));
				}
			}
		}

		return new MirFunction(
			instance,
			body.Revision,
			body.Signature,
			body.Entry,
			body.Locals,
			values.ToImmutable(),
			places.ToImmutable(),
			body.Scopes
				.OrderBy(scope => scope.Id.Ordinal)
				.ToImmutableArray(),
			body.Blocks,
			MirEdgeTable.Create(body),
			origins.ToImmutable(),
			MirObligationTable.Create(body),
			body.GraphState);
	}

	/// <summary>
	/// Checks that every revision-stamped table entry agrees with the supplied
	/// revision.
	/// </summary>
	internal bool MatchesRevision(MirGraphRevision revision)
	{
		if (!ReferenceEquals(GraphRevision, revision))
			return false;

		if (BodyInstanceId.Revision != revision)
			return false;

		if (!EdgeTable.Entries.All(entry => entry.Id.Revision == revision))
			return false;

		return ObligationTable.Entries.All(entry => entry.Id.Revision == revision);
	}
}
