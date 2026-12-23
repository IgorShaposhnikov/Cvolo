using System.Collections.Immutable;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.Ownership;

/// <summary>
/// Stable logical member identity: the declaring type and declaration
/// ordinal, never the member spelling or a physical layout offset.
/// </summary>
internal readonly record struct PlaceMemberId(TypeIdentity? DeclaringType, int Ordinal)
{
	internal bool IsValid => Ordinal >= 0;
}

/// <summary>
/// Stable union variant identity scoped to its owning tagged type. The
/// ordinal selects a logical variant, not a physical tag byte.
/// </summary>
internal readonly record struct VariantId(TypeIdentity OwnerType, int Ordinal)
{
	internal bool IsValid => OwnerType is not null && Ordinal >= 0;
}

/// <summary>
/// Kinds of evidence a place fact depends on. Every dependency carries an
/// identity and, where relevant, a program point or version token.
/// </summary>
internal enum PlaceDependencyKind
{
	Definition,
	IndexEvaluation,
	StorageRoot,
	BorrowRoot,
	Provenance,
	ProgramPoint,
	Authority
}

/// <summary>
/// One proof or provenance dependency of a logical place. This remains a
/// finite symbolic token; it is never a runtime ownership flag.
/// </summary>
internal readonly record struct PlaceDependency(
	PlaceDependencyKind Kind,
	MirValueId? Value = null,
	MirProgramPoint? Point = null,
	StorageId? Storage = null,
	BorrowId? Borrow = null,
	int Version = 0)
{
	internal static PlaceDependency Definition(MirValueId value)
	{
		return new PlaceDependency(PlaceDependencyKind.Definition, value,
			MirProgramPoint.Operation(value.Block, value.Ordinal));
	}

	internal static PlaceDependency IndexEvaluation(MirValueId value, int version = 0)
	{
		return new PlaceDependency(PlaceDependencyKind.IndexEvaluation, value,
			MirProgramPoint.Operation(value.Block, value.Ordinal), Version: version);
	}

	internal static PlaceDependency StorageRoot(StorageId storage)
	{
		return new PlaceDependency(PlaceDependencyKind.StorageRoot, Storage: storage);
	}

	internal static PlaceDependency BorrowRoot(BorrowId borrow)
	{
		return new PlaceDependency(PlaceDependencyKind.BorrowRoot, Borrow: borrow);
	}

	internal static PlaceDependency Provenance(StorageId storage)
	{
		return new PlaceDependency(PlaceDependencyKind.Provenance, Storage: storage);
	}

	internal static PlaceDependency At(PlaceDependencyKind kind, MirProgramPoint point)
	{
		return new PlaceDependency(kind, Point: point);
	}
}

/// <summary>
/// Capability exposed by a canonical place projection. Exclusive borrowing
/// policy is checked separately and is not encoded as place validity.
/// </summary>
[Flags]
internal enum PlaceCapability
{
	None = 0,
	Read = 1,
	Write = 2,
	Move = 4,
	Borrow = 8,
	Own = 16,
	Destroy = 32,
	UnsafeRaw = 64
}

/// <summary>
/// Logical projection kinds supported by the place identity vocabulary.
/// Each projection carries its typed result and required identity evidence.
/// </summary>
internal enum PlaceProjectionKind
{
	Field,
	FixedIndex,
	DynamicIndex,
	VariantPayload,
	Dereference,
	Slice,
	View,
	Embed
}

/// <summary>
/// One immutable typed projection step. Field and embed steps use stable
/// member ordinals, fixed indices use the canonical integer, and dynamic
/// indices retain the evaluated MIR value plus its dependency/version set.
/// </summary>
internal sealed record PlaceProjection
{
	private PlaceProjection(PlaceProjectionKind kind, TypeIdentity resultType, PlaceMemberId? member = null,
		int ordinal = -1, int? fixedIndex = null, MirValueId? evaluatedIndex = null,
		ImmutableArray<PlaceDependency> dependencies = default, int? extent = null,
		VariantId? variant = null, BorrowId? borrow = null)
	{
		Kind = kind;
		ResultType = resultType;
		Member = member;
		Ordinal = ordinal;
		FixedIndexValue = fixedIndex;
		EvaluatedIndex = evaluatedIndex;
		Dependencies = dependencies.IsDefault ? ImmutableArray<PlaceDependency>.Empty : dependencies;
		Extent = extent;
		Variant = variant;
		Borrow = borrow;
	}

	internal PlaceProjectionKind Kind { get; }

	internal TypeIdentity ResultType { get; }

	internal PlaceMemberId? Member { get; }

	internal int Ordinal { get; }

	internal int? FixedIndexValue { get; }

	internal int? Index => FixedIndexValue;

	internal MirValueId? EvaluatedIndex { get; }

	internal ImmutableArray<PlaceDependency> Dependencies { get; }

	internal ImmutableArray<PlaceDependency> IndexDependencies => Dependencies;

	internal int? Extent { get; }

	internal VariantId? Variant { get; }

	internal BorrowId? Borrow { get; }

	internal bool IsDynamicIndex => Kind == PlaceProjectionKind.DynamicIndex;

	internal static PlaceProjection Field(PlaceMemberId member, TypeIdentity resultType)
	{
		return new PlaceProjection(PlaceProjectionKind.Field, resultType, member: member, ordinal: member.Ordinal);
	}

	internal static PlaceProjection Field(int memberOrdinal, TypeIdentity declaringType, TypeIdentity resultType)
	{
		return Field(new PlaceMemberId(declaringType, memberOrdinal), resultType);
	}

	internal static PlaceProjection FixedIndex(int index, TypeIdentity resultType)
	{
		return new PlaceProjection(PlaceProjectionKind.FixedIndex, resultType, ordinal: index, fixedIndex: index);
	}

	internal static PlaceProjection DynamicIndex(MirValueId evaluatedValue, TypeIdentity resultType,
		ImmutableArray<PlaceDependency> dependencies = default, int? extent = null)
	{
		var selected = dependencies.IsDefault ? ImmutableArray<PlaceDependency>.Empty : dependencies;
		if (!selected.Any(dependency => dependency.Kind is PlaceDependencyKind.Definition or PlaceDependencyKind.IndexEvaluation
			&& dependency.Value == evaluatedValue))
		{
			selected = selected.Insert(0, PlaceDependency.IndexEvaluation(evaluatedValue));
		}

		return new PlaceProjection(PlaceProjectionKind.DynamicIndex, resultType,
			evaluatedIndex: evaluatedValue, dependencies: selected, extent: extent);
	}

	internal static PlaceProjection VariantPayload(VariantId variant, TypeIdentity payloadType)
	{
		return new PlaceProjection(PlaceProjectionKind.VariantPayload, payloadType,
			ordinal: variant.Ordinal, variant: variant);
	}

	internal static PlaceProjection VariantPayload(TypeIdentity ownerType, int variantOrdinal, TypeIdentity payloadType)
	{
		return VariantPayload(new VariantId(ownerType, variantOrdinal), payloadType);
	}

	internal static PlaceProjection Dereference(BorrowId borrow, TypeIdentity resultType)
	{
		return new PlaceProjection(PlaceProjectionKind.Dereference, resultType, borrow: borrow);
	}

	internal static PlaceProjection Slice(TypeIdentity resultType)
	{
		return new PlaceProjection(PlaceProjectionKind.Slice, resultType);
	}

	internal static PlaceProjection View(TypeIdentity resultType)
	{
		return new PlaceProjection(PlaceProjectionKind.View, resultType);
	}

	internal static PlaceProjection Embed(PlaceMemberId member, TypeIdentity resultType)
	{
		return new PlaceProjection(PlaceProjectionKind.Embed, resultType, member: member, ordinal: member.Ordinal);
	}

	public bool Equals(PlaceProjection? other)
	{
		if (other is null)
		{
			return false;
		}

		if (ReferenceEquals(this, other))
		{
			return true;
		}

		return Kind == other.Kind
			&& ResultType.Equals(other.ResultType)
			&& Member == other.Member
			&& Ordinal == other.Ordinal
			&& FixedIndexValue == other.FixedIndexValue
			&& EvaluatedIndex == other.EvaluatedIndex
			&& Extent == other.Extent
			&& Variant == other.Variant
			&& Borrow == other.Borrow
			&& Dependencies.SequenceEqual(other.Dependencies);
	}

	public override int GetHashCode()
	{
		var hash = new HashCode();
		hash.Add(Kind);
		hash.Add(ResultType);
		hash.Add(Member);
		hash.Add(Ordinal);
		hash.Add(FixedIndexValue);
		hash.Add(EvaluatedIndex);
		hash.Add(Extent);
		hash.Add(Variant);
		hash.Add(Borrow);
		foreach (var dependency in Dependencies)
		{
			hash.Add(dependency);
		}

		return hash.ToHashCode();
	}
}
