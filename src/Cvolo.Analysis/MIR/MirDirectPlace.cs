using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.MIR;

internal enum MirProjectionKind
{
	Field,
	FixedIndex,
	DynamicIndex
}

/// <summary>
/// A selected logical field or array element. Dynamic indices retain
/// the evaluated operand, not the source variable or an address offset.
/// </summary>
internal readonly record struct MirLogicalProjection(MirProjectionKind Kind, int Ordinal, TypeIdentity Type, MirValueId? Index = null)
{
	/// <summary>
	/// The verified fixed-array domain of a dynamic projection. An absent
	/// extent describes an unknown domain and cannot narrow an origin set.
	/// </summary>
	internal int? Extent { get; init; }
}

internal enum MirLogicalRelation
{
	Unknown,
	Disjoint,
	Identical,
	Contains,
	ContainedBy
}

/// <summary>
/// Direct local storage and its typed projection recipe in one graph.
/// Indirect, raw-union and tagged-payload places require separate
/// provenance or variant evidence and cannot establish direct disjointness.
/// The recipe is not a proof of runtime singleton, liveness or noalias.
/// </summary>
internal sealed record MirDirectPlace(MirGraphRevision Revision, HirLocalId Local, TypeIdentity RootType, ImmutableArray<MirLogicalProjection> Projections)
{
	internal bool HasDynamicIndex => Projections.Any(projection => projection.Kind == MirProjectionKind.DynamicIndex);

	/// <summary>
	/// Resolves the logical path from verified MIR without recovering
	/// source syntax, field names, or physical offsets.
	/// </summary>
	internal static MirDirectPlace? Resolve(MirBody body, MirPlaceId place, Func<MirDereferenceAddress, MirDirectPlace?>? resolveReference = null)
	{
		var projections = new List<MirLogicalProjection>();
		var visited = new HashSet<MirPlaceId>();
		while (visited.Add(place))
		{
			switch (Instruction(place.Block, place.Ordinal))
			{
				case MirLocalAddress local:
					projections.Reverse();
					return new MirDirectPlace(body.Revision, local.Local, local.Type, projections.ToImmutableArray());

				case MirDereferenceAddress dereference when resolveReference?.Invoke(dereference) is { } target:
					projections.Reverse();
					return target with { Projections = target.Projections.AddRange(projections) };

				case MirFieldAddress field:
					projections.Add(new MirLogicalProjection(MirProjectionKind.Field, field.FieldOrdinal, field.Type));
					place = field.Receiver;
					break;

				case MirIndexAddress index:
					if (Instruction(index.Index.Block, index.Index.Ordinal) is not MirValueInstruction operand)
						return null;

					if (operand is MirIntegerConstant literal && literal.Value < (ulong)index.Extent)
						projections.Add(new MirLogicalProjection(MirProjectionKind.FixedIndex, (int)literal.Value, index.Type));
					else
						projections.Add(new MirLogicalProjection(MirProjectionKind.DynamicIndex, -1, index.Type, index.Index) { Extent = index.Extent });

					place = index.Receiver;
					break;

				default:
					return null;
			}
		}

		return null;

		MirInstruction? Instruction(MirBlockId block, int ordinal)
		{
			if (!ReferenceEquals(block.Revision, body.Revision) || block.Ordinal < 0 || block.Ordinal >= body.Blocks.Length)
				return null;

			var instructions = body.Blocks[block.Ordinal].Instructions;
			return ordinal >= 0 && ordinal < instructions.Length ? instructions[ordinal] : null;
		}
	}

	/// <summary>
	/// Compares logical paths within a revision. Dynamic projections need
	/// evaluated-index and instance evidence; even equal static operand
	/// identities may execute in different loop iterations.
	/// </summary>
	internal MirLogicalRelation Relate(MirDirectPlace other)
	{
		if (!ReferenceEquals(Revision, other.Revision))
			return MirLogicalRelation.Unknown;

		if (Local != other.Local)
			return MirLogicalRelation.Disjoint;

		if (!RootType.Equals(other.RootType))
			return MirLogicalRelation.Unknown;

		var length = Math.Min(Projections.Length, other.Projections.Length);
		for (var index = 0; index < length; index++)
		{
			var left = Projections[index];
			var right = other.Projections[index];
			if (left.Kind != right.Kind || left.Kind == MirProjectionKind.DynamicIndex)
				return MirLogicalRelation.Unknown;

			if (left.Ordinal != right.Ordinal)
				return MirLogicalRelation.Disjoint;

			if (!left.Type.Equals(right.Type))
				return MirLogicalRelation.Unknown;
		}

		if (Projections.Length == other.Projections.Length)
			return MirLogicalRelation.Identical;

		return Projections.Length < other.Projections.Length ? MirLogicalRelation.Contains : MirLogicalRelation.ContainedBy;
	}

	/// <summary>
	/// Preserves the selected direct static replacement subset. Dynamic
	/// and indirect moves require the independent access/overlap proof.
	/// </summary>
	internal static bool AreStaticallyDisjoint(MirBody body, MirPlaceId left, MirPlaceId right)
	{
		var first = Resolve(body, left);
		var second = Resolve(body, right);
		return first is { HasDynamicIndex: false } && second is { HasDynamicIndex: false }
			&& first.Relate(second) == MirLogicalRelation.Disjoint;
	}
}
