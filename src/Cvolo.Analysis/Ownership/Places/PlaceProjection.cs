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
	/// <summary>
	/// Indicates whether the ordinal identifies a declared member.
	/// </summary>
	internal bool IsValid => Ordinal >= 0;
}

/// <summary>
/// Stable union variant identity scoped to its owning tagged type. The
/// ordinal selects a logical variant, not a physical tag byte.
/// </summary>
internal readonly record struct VariantId(TypeIdentity OwnerType, int Ordinal)
{
	/// <summary>
	/// Indicates whether the owner type is present and the ordinal is non-negative.
	/// </summary>
	internal bool IsValid => OwnerType is not null && Ordinal >= 0;
}

/// <summary>
/// Kinds of evidence a place fact depends on. Every dependency carries an
/// identity and, where relevant, a program point or version token.
/// </summary>
internal enum PlaceDependencyKind
{
	/// <summary>
	/// The dependency depends on a value definition site.
	/// </summary>
	Definition,

	/// <summary>
	/// The dependency depends on an evaluated index value.
	/// </summary>
	IndexEvaluation,

	/// <summary>
	/// The dependency depends on a storage root origin.
	/// </summary>
	StorageRoot,

	/// <summary>
	/// The dependency depends on a borrow root identity.
	/// </summary>
	BorrowRoot,

	/// <summary>
	/// The dependency depends on storage provenance.
	/// </summary>
	Provenance,

	/// <summary>
	/// The dependency depends on a concrete program point.
	/// </summary>
	ProgramPoint,

	/// <summary>
	/// The dependency depends on an authority token.
	/// </summary>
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
	/// <summary>
	/// Creates a dependency on a value definition at its operation point.
	/// </summary>
	internal static PlaceDependency Definition(MirValueId value)
	{
		return new PlaceDependency(
			PlaceDependencyKind.Definition,
			value,
			MirProgramPoint.Operation(value.Block, value.Ordinal));
	}

	/// <summary>
	/// Creates a dependency on an evaluated index value with its version.
	/// </summary>
	internal static PlaceDependency IndexEvaluation(MirValueId value, int version = 0)
	{
		return new PlaceDependency(
			PlaceDependencyKind.IndexEvaluation,
			value,
			MirProgramPoint.Operation(value.Block, value.Ordinal),
			Version: version);
	}

	/// <summary>
	/// Creates a dependency on a canonical storage root.
	/// </summary>
	internal static PlaceDependency StorageRoot(StorageId storage)
	{
		return new PlaceDependency(PlaceDependencyKind.StorageRoot, Storage: storage);
	}

	/// <summary>
	/// Creates a dependency on a borrow root identity.
	/// </summary>
	internal static PlaceDependency BorrowRoot(BorrowId borrow)
	{
		return new PlaceDependency(PlaceDependencyKind.BorrowRoot, Borrow: borrow);
	}

	/// <summary>
	/// Creates a provenance dependency on a storage origin.
	/// </summary>
	internal static PlaceDependency Provenance(StorageId storage)
	{
		return new PlaceDependency(PlaceDependencyKind.Provenance, Storage: storage);
	}

	/// <summary>
	/// Creates a dependency anchored at a program point.
	/// </summary>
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
	/// <summary>
	/// Grants no capability over the place.
	/// </summary>
	None = 0,

	/// <summary>
	/// Allows reading the place value.
	/// </summary>
	Read = 1,

	/// <summary>
	/// Allows writing the place value.
	/// </summary>
	Write = 2,

	/// <summary>
	/// Allows moving the place value.
	/// </summary>
	Move = 4,

	/// <summary>
	/// Allows borrowing the place value.
	/// </summary>
	Borrow = 8,

	/// <summary>
	/// Allows owning the place resource.
	/// </summary>
	Own = 16,

	/// <summary>
	/// Allows destroying the place value.
	/// </summary>
	Destroy = 32,

	/// <summary>
	/// Marks a raw pointer capability without safe provenance guarantees.
	/// </summary>
	UnsafeRaw = 64
}

/// <summary>
/// Logical projection kinds supported by the place identity vocabulary.
/// Each projection carries its typed result and required identity evidence.
/// </summary>
internal enum PlaceProjectionKind
{
	/// <summary>
	/// Selects a struct field by stable member ordinal.
	/// </summary>
	Field,

	/// <summary>
	/// Selects a fixed array element by constant index.
	/// </summary>
	FixedIndex,

	/// <summary>
	/// Selects an array element by an evaluated runtime index.
	/// </summary>
	DynamicIndex,

	/// <summary>
	/// Selects the active payload of a union variant.
	/// </summary>
	VariantPayload,

	/// <summary>
	/// Dereferences a borrow place handle.
	/// </summary>
	Dereference,

	/// <summary>
	/// Selects a slice view of the underlying storage.
	/// </summary>
	Slice,

	/// <summary>
	/// Selects a view over the underlying storage.
	/// </summary>
	View,

	/// <summary>
	/// Selects an embedded value by stable member ordinal.
	/// </summary>
	Embed
}

/// <summary>
/// One immutable typed projection step. Field and embed steps use stable
/// member ordinals, fixed indices use the canonical integer, and dynamic
/// indices retain the evaluated MIR value plus its dependency/version set.
/// </summary>
internal sealed record PlaceProjection
{
	/// <summary>
	/// Creates a normalized projection and replaces default dependency arrays with empty arrays.
	/// </summary>
	private PlaceProjection(
		PlaceProjectionKind kind,
		TypeIdentity resultType,
		PlaceMemberId? member = null,
		int ordinal = -1,
		int? fixedIndex = null,
		MirValueId? evaluatedIndex = null,
		ImmutableArray<PlaceDependency> dependencies = default,
		int? extent = null,
		VariantId? variant = null,
		BorrowId? borrow = null)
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

	/// <summary>
	/// Gets the fixed index value for compatibility with fixed-index callers.
	/// </summary>
	internal int? Index
	{
		get => FixedIndexValue;
	}

	internal MirValueId? EvaluatedIndex { get; }

	internal ImmutableArray<PlaceDependency> Dependencies { get; }

	/// <summary>
	/// Gets the dependency set used to identify the index evaluation.
	/// </summary>
	internal ImmutableArray<PlaceDependency> IndexDependencies
	{
		get => Dependencies;
	}

	internal int? Extent { get; }

	internal VariantId? Variant { get; }

	internal BorrowId? Borrow { get; }

	/// <summary>
	/// Indicates whether the projection selects a dynamic runtime index.
	/// </summary>
	internal bool IsDynamicIndex => Kind == PlaceProjectionKind.DynamicIndex;

	/// <summary>
	/// Creates a field projection from an existing stable member identity.
	/// </summary>
	internal static PlaceProjection Field(PlaceMemberId member, TypeIdentity resultType)
	{
		return new PlaceProjection(PlaceProjectionKind.Field, resultType, member: member, ordinal: member.Ordinal);
	}

	/// <summary>
	/// Creates a field projection from an owner type and member ordinal.
	/// </summary>
	internal static PlaceProjection Field(int memberOrdinal, TypeIdentity declaringType, TypeIdentity resultType)
	{
		return Field(new PlaceMemberId(declaringType, memberOrdinal), resultType);
	}

	/// <summary>
	/// Creates a fixed-index projection for a constant array index.
	/// </summary>
	internal static PlaceProjection FixedIndex(int index, TypeIdentity resultType)
	{
		return new PlaceProjection(PlaceProjectionKind.FixedIndex, resultType, ordinal: index, fixedIndex: index);
	}

	/// <summary>
	/// Creates a dynamic-index projection and records the evaluated index dependency when absent.
	/// </summary>
	internal static PlaceProjection DynamicIndex(
		MirValueId evaluatedValue,
		TypeIdentity resultType,
		ImmutableArray<PlaceDependency> dependencies = default,
		int? extent = null)
	{
		var selected = dependencies.IsDefault ? ImmutableArray<PlaceDependency>.Empty : dependencies;
		if (!selected.Any(IsIndexDependency))
		{
			selected = selected.Insert(0, PlaceDependency.IndexEvaluation(evaluatedValue));
		}

		return new PlaceProjection(
			PlaceProjectionKind.DynamicIndex,
			resultType,
			evaluatedIndex: evaluatedValue,
			dependencies: selected,
			extent: extent);

		// <summary>
		// Checks whether a dependency already records the evaluated index value.
		// </summary>
		bool IsIndexDependency(PlaceDependency dependency)
		{
			if (dependency.Kind is not (PlaceDependencyKind.Definition or PlaceDependencyKind.IndexEvaluation))
			{
				return false;
			}

			return dependency.Value == evaluatedValue;
		}
	}

	/// <summary>
	/// Creates a variant-payload projection from an existing variant identity.
	/// </summary>
	internal static PlaceProjection VariantPayload(VariantId variant, TypeIdentity payloadType)
	{
		return new PlaceProjection(
			PlaceProjectionKind.VariantPayload,
			payloadType,
			ordinal: variant.Ordinal,
			variant: variant);
	}

	/// <summary>
	/// Creates a variant-payload projection from an owner type and variant ordinal.
	/// </summary>
	internal static PlaceProjection VariantPayload(TypeIdentity ownerType, int variantOrdinal, TypeIdentity payloadType)
	{
		return VariantPayload(new VariantId(ownerType, variantOrdinal), payloadType);
	}

	/// <summary>
	/// Creates a dereference projection for a borrow handle.
	/// </summary>
	internal static PlaceProjection Dereference(BorrowId borrow, TypeIdentity resultType)
	{
		return new PlaceProjection(PlaceProjectionKind.Dereference, resultType, borrow: borrow);
	}

	/// <summary>
	/// Creates a slice projection with the requested result type.
	/// </summary>
	internal static PlaceProjection Slice(TypeIdentity resultType)
	{
		return new PlaceProjection(PlaceProjectionKind.Slice, resultType);
	}

	/// <summary>
	/// Creates a view projection with the requested result type.
	/// </summary>
	internal static PlaceProjection View(TypeIdentity resultType)
	{
		return new PlaceProjection(PlaceProjectionKind.View, resultType);
	}

	/// <summary>
	/// Creates an embed projection from a stable member identity.
	/// </summary>
	internal static PlaceProjection Embed(PlaceMemberId member, TypeIdentity resultType)
	{
		return new PlaceProjection(PlaceProjectionKind.Embed, resultType, member: member, ordinal: member.Ordinal);
	}

	/// <summary>
	/// Compares projections by kind, result type, evidence fields, and dependency order.
	/// </summary>
	public bool Equals(PlaceProjection? other)
	{
		if (other is null)
			return false;

		if (ReferenceEquals(this, other))
			return true;

		if (Kind != other.Kind)
			return false;

		if (!ResultType.Equals(other.ResultType))
			return false;

		if (Member != other.Member)
			return false;

		if (Ordinal != other.Ordinal)
			return false;

		if (FixedIndexValue != other.FixedIndexValue)
			return false;

		if (EvaluatedIndex != other.EvaluatedIndex)
			return false;

		if (Extent != other.Extent)
			return false;

		if (Variant != other.Variant)
			return false;

		if (Borrow != other.Borrow)
			return false;

		return Dependencies.SequenceEqual(other.Dependencies);
	}

	/// <summary>
	/// Computes a hash code consistent with projection structural equality.
	/// </summary>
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
