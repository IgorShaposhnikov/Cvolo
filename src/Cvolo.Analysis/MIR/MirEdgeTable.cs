using System.Collections.Immutable;

namespace Cvolo.Analysis.MIR;

internal sealed record MirEdgeEntry(MirEdgeId Id, MirEdge Edge, MirProgramPoint Origin);

/// <summary>
/// Deterministic edge table for one immutable graph revision. An absent
/// entry is an error, never a default edge.
/// </summary>
internal sealed record MirEdgeTable(ImmutableArray<MirEdgeEntry> Entries)
{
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

		return Entries.Length == expected.Count && Entries.Select(entry => entry.Id).SequenceEqual(expected);
	}
}
