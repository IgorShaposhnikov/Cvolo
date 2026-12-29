using System.Collections.Immutable;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// One ordered edge entry with its revision-scoped identity and origin point.
/// </summary>
internal sealed record MirEdgeEntry(MirEdgeId Id, MirEdge Edge, MirProgramPoint Origin);

/// <summary>
/// Deterministic edge table for one immutable graph revision. An absent
/// entry is an error, never a default edge.
/// </summary>
internal sealed record MirEdgeTable(ImmutableArray<MirEdgeEntry> Entries)
{
	/// <summary>
	/// Builds the deterministic edge table for one graph revision in block
	/// and successor order.
	/// </summary>
	internal static MirEdgeTable Create(MirBody body)
	{
		var entries = ImmutableArray.CreateBuilder<MirEdgeEntry>();

		foreach (var block in body.Blocks.OrderBy(block => block.Id.Ordinal))
		{
			var ordinal = 0;

			foreach (var edge in MirControlFlow.Successors(block.Terminator))
			{
				var id = new MirEdgeId(body.Revision, block.Id, ordinal++);
				entries.Add(new MirEdgeEntry(id, edge, MirProgramPoint.ForEdge(id)));
			}
		}

		return new MirEdgeTable(entries.ToImmutable());
	}

	/// <summary>
	/// Looks up one edge entry by identity, returning <see langword="false"/>
	/// when the table does not contain it.
	/// </summary>
	internal bool TryGet(MirEdgeId id, out MirEdgeEntry entry)
	{
		foreach (var candidate in Entries)
		{
			if (candidate.Id == id)
			{
				entry = candidate;

				return true;
			}
		}

		entry = null!;

		return false;
	}

	/// <summary>
	/// Checks that the table contains exactly the expected edge identities
	/// for the supplied graph revision.
	/// </summary>
	internal bool IsCompleteFor(MirBody body)
	{
		if (Entries.IsDefault)
			return false;

		var expected = ImmutableArray.CreateBuilder<MirEdgeId>();

		foreach (var block in body.Blocks)
		{
			var ordinal = 0;

			foreach (var _ in MirControlFlow.Successors(block.Terminator))
			{
				expected.Add(new MirEdgeId(body.Revision, block.Id, ordinal++));
			}
		}

		if (Entries.Length != expected.Count)
			return false;

		var actualIds = Entries
			.Select(entry => entry.Id);

		return actualIds.SequenceEqual(expected);
	}
}
