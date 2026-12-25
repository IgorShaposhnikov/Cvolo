using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Ownership;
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
/// The canonical <see cref="PlaceKey"/> carries the identity; aliases,
/// raw unions and tagged payloads require separate provenance or variant
/// evidence and cannot establish direct disjointness.
/// </summary>
internal sealed record MirDirectPlace(MirGraphRevision Revision, HirLocalId Local, TypeIdentity RootType, ImmutableArray<MirLogicalProjection> Projections)
{
	internal bool IsParameter { get; init; }

	internal bool HasDynamicIndex => Projections.Any(projection => projection.Kind == MirProjectionKind.DynamicIndex);

	internal PlaceKey Key
	{
		get
		{
			var root = IsParameter ? PlaceKey.Parameter(Local, RootType) : PlaceKey.Local(Local, RootType);
			foreach (var projection in Projections)
			{
				switch (projection.Kind)
				{
					case MirProjectionKind.Field:
						root = root.Append(PlaceProjection.Field(new PlaceMemberId(null, projection.Ordinal), projection.Type));
						break;

					case MirProjectionKind.FixedIndex:
						root = root.Append(PlaceProjection.FixedIndex(projection.Ordinal, projection.Type));
						break;

					case MirProjectionKind.DynamicIndex when projection.Index is { } index:
						root = root.Append(PlaceProjection.DynamicIndex(index, projection.Type, extent: projection.Extent));
						break;
				}
			}

			return root;
		}
	}

	/// <summary>
	/// Resolves the canonical logical path from verified MIR without
	/// recovering source syntax, field names, or physical offsets.
	/// </summary>
	internal static PlaceKey? ResolvePlace(MirBody body, MirPlaceId place, Func<MirDereferenceAddress, PlaceKey?>? resolveReference = null)
	{
		var projections = new List<PlaceProjection>();
		var visited = new HashSet<MirPlaceId>();
		while (visited.Add(place))
		{
			switch (Instruction(body, place.Block, place.Ordinal))
			{
				case MirLocalAddress local:
					projections.Reverse();
					var isParameter = body.Locals[local.Local.Ordinal] is { IsParameter: true };
					var root = isParameter ? PlaceKey.Parameter(local.Local, local.Type) : PlaceKey.Local(local.Local, local.Type);
					return root.AppendRange(projections.ToImmutableArray());

				case MirGlobalAddress global:
					projections.Reverse();
					var capability = global.IsWritable
						? PlaceCapability.Read | PlaceCapability.Write | PlaceCapability.Borrow
						: PlaceCapability.Read | PlaceCapability.Borrow;
					return PlaceKey.Global(global.Global, global.Type, capability).AppendRange(projections.ToImmutableArray());

				case MirDeferCaptureAddress capture:
					projections.Reverse();
					var captureRoot = PlaceKey.Local(capture.Local, capture.Type,
						PlaceCapability.Read | PlaceCapability.Borrow);
					return captureRoot.AppendRange(projections.ToImmutableArray());

				case MirDereferenceAddress dereference:
					if (resolveReference?.Invoke(dereference) is { } resolved)
					{
						projections.Reverse();
						return resolved.AppendRange(projections.ToImmutableArray());
					}

					projections.Reverse();
					var borrow = BorrowId.At(dereference.Reference, dereference.Type);
					var origin = new PlaceOrigin(PlaceOriginKind.Derived,
						ImmutableArray.Create(PlaceDependency.BorrowRoot(borrow)), ProvenanceComplete: false, Borrow: borrow);
					var derived = PlaceKey.Derived(origin, dereference.Type,
						PlaceCapability.Read | PlaceCapability.Borrow | (dereference.IsWritable ? PlaceCapability.Write : PlaceCapability.None));
					return derived.Append(PlaceProjection.Dereference(borrow, dereference.Type))
						.AppendRange(projections.ToImmutableArray());

				case MirSliceAddress slice:
					projections.Reverse();
					var sliceType = Instruction(body, slice.Slice) is MirValueInstruction sliceValue
						? sliceValue.Type : slice.Type;
					var sliceDependencies = ImmutableArray.Create(new PlaceDependency(PlaceDependencyKind.Provenance,
						Value: slice.Slice, Point: MirProgramPoint.Operation(slice.Slice.Block, slice.Slice.Ordinal)));
					var sliceOrigin = new PlaceOrigin(PlaceOriginKind.Derived, sliceDependencies, ProvenanceComplete: false);
					var sliceRoot = PlaceKey.Derived(sliceOrigin, sliceType);
					var indexProjection = Instruction(body, slice.Index) is MirIntegerConstant literal
						? PlaceProjection.FixedIndex((int)literal.Value, slice.Type)
						: PlaceProjection.DynamicIndex(slice.Index, slice.Type,
							ImmutableArray.Create(PlaceDependency.IndexEvaluation(slice.Index)));
					return sliceRoot.Append(PlaceProjection.Slice(sliceType))
						.Append(indexProjection)
						.AppendRange(projections.ToImmutableArray());

				case MirFieldAddress field:
					projections.Add(PlaceProjection.Field(new PlaceMemberId(null, field.FieldOrdinal), field.Type));
					place = field.Receiver;
					break;

				case MirPayloadAddress payload:
					var ownerType = PlaceType(body, payload.Receiver);
					var variant = new VariantId(ownerType, payload.VariantOrdinal);
					projections.Add(PlaceProjection.VariantPayload(variant, payload.Type));
					place = payload.Receiver;
					break;

				case MirIndexAddress index:
					if (Instruction(body, index.Index) is not MirValueInstruction operand)
					{
						return null;
					}

					if (operand is MirIntegerConstant constant && constant.Value < (ulong)index.Extent)
					{
						projections.Add(PlaceProjection.FixedIndex((int)constant.Value, index.Type));
					}
					else
					{
						projections.Add(PlaceProjection.DynamicIndex(index.Index, index.Type,
							ImmutableArray.Create(PlaceDependency.IndexEvaluation(index.Index)), index.Extent));
					}

					place = index.Receiver;
					break;

				default:
					return null;
			}
		}

		return null;
	}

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
					var isParameter = body.Locals[local.Local.Ordinal] is { IsParameter: true };
					return new MirDirectPlace(body.Revision, local.Local, local.Type, projections.ToImmutableArray())
					{
						IsParameter = isParameter
					};

				case MirDereferenceAddress dereference when resolveReference?.Invoke(dereference) is { } target:
					projections.Reverse();
					return target with { Projections = target.Projections.AddRange(projections) };

				case MirFieldAddress field:
					projections.Add(new MirLogicalProjection(MirProjectionKind.Field, field.FieldOrdinal, field.Type));
					place = field.Receiver;
					break;

				case MirIndexAddress index:
					if (Instruction(index.Index.Block, index.Index.Ordinal) is not MirValueInstruction operand)
					{
						return null;
					}

					if (operand is MirIntegerConstant literal && literal.Value < (ulong)index.Extent)
					{
						projections.Add(new MirLogicalProjection(MirProjectionKind.FixedIndex, (int)literal.Value, index.Type));
					}
					else
					{
						projections.Add(new MirLogicalProjection(MirProjectionKind.DynamicIndex, -1, index.Type, index.Index)
						{
							Extent = index.Extent
						});
					}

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
			{
				return null;
			}

			var instructions = body.Blocks[block.Ordinal].Instructions;
			return ordinal >= 0 && ordinal < instructions.Length ? instructions[ordinal] : null;
		}
	}

	/// <summary>
	/// Compares logical paths within a revision through the canonical
	/// relation service. Dynamic equality requires the same evaluated value
	/// and dependency/version evidence; distinct roots remain disjoint for
	/// direct inline storage only.
	/// </summary>
	internal MirLogicalRelation Relate(MirDirectPlace other)
	{
		if (!ReferenceEquals(Revision, other.Revision))
		{
			return MirLogicalRelation.Unknown;
		}

		var relation = OverlapAnalysis.Relate(Key, other.Key);
		if (relation.SameLogicalPlace)
		{
			return MirLogicalRelation.Identical;
		}

		if (relation.LeftContainsRight)
		{
			return MirLogicalRelation.Contains;
		}

		if (relation.RightContainsLeft)
		{
			return MirLogicalRelation.ContainedBy;
		}

		if (relation.ProvenDisjoint)
		{
			return MirLogicalRelation.Disjoint;
		}

		return MirLogicalRelation.Unknown;
	}

	/// <summary>
	/// Checks that two direct places have proven disjoint logical storage.
	/// Dynamic projections are admitted only when the canonical relation
	/// proves storage disjointness; indirect places remain unresolved.
	/// </summary>
	internal static bool AreStaticallyDisjoint(MirBody body, MirPlaceId left, MirPlaceId right)
	{
		var first = Resolve(body, left);
		var second = Resolve(body, right);
		return first is not null && second is not null
			&& first.Relate(second) == MirLogicalRelation.Disjoint;
	}

	private static TypeIdentity PlaceType(MirBody body, MirPlaceId place)
	{
		if (place.Block.Ordinal < 0 || place.Block.Ordinal >= body.Blocks.Length)
		{
			return TypeSymbol.Int.Identity;
		}

		var instructions = body.Blocks[place.Block.Ordinal].Instructions;
		if (place.Ordinal < 0 || place.Ordinal >= instructions.Length)
		{
			return TypeSymbol.Int.Identity;
		}

		return instructions[place.Ordinal] switch
		{
			MirPlaceInstruction instruction => instruction.Type,
			MirValueInstruction instruction => instruction.Type,
			_ => TypeSymbol.Int.Identity
		};
	}

	private static MirInstruction? Instruction(MirBody body, MirValueId value)
	{
		if (value.Block.Ordinal < 0 || value.Block.Ordinal >= body.Blocks.Length)
		{
			return null;
		}

		var instructions = body.Blocks[value.Block.Ordinal].Instructions;
		return value.Ordinal >= 0 && value.Ordinal < instructions.Length ? instructions[value.Ordinal] : null;
	}

	private static MirInstruction? Instruction(MirBody body, MirBlockId block, int ordinal)
	{
		if (!ReferenceEquals(block.Revision, body.Revision) || block.Ordinal < 0 || block.Ordinal >= body.Blocks.Length)
		{
			return null;
		}

		var instructions = body.Blocks[block.Ordinal].Instructions;
		return ordinal >= 0 && ordinal < instructions.Length ? instructions[ordinal] : null;
	}
}
