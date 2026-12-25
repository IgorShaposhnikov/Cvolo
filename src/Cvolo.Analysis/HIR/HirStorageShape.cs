using System.Collections.Immutable;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;

namespace Cvolo.Analysis.HIR;

/// <summary>
/// Logical storage contracts, independent of target layout and mutable
/// semantic symbols. Struct field order is declaration order.
/// </summary>
internal abstract record HirStorageShape(TypeIdentity Type)
{
	/// <summary>
	/// Stable member identity for a logical field or variant ordinal inside
	/// this storage shape. The member name and physical offset never
	/// participate in place identity.
	/// </summary>
	internal PlaceMemberId MemberIdentity(int ordinal)
	{
		return new PlaceMemberId(Type, ordinal);
	}
}
internal sealed record HirStructShape(TypeIdentity Type, ImmutableArray<HirStorageField> Fields) : HirStorageShape(Type)
{
	/// <summary>
	/// The selected user destructor, when present. Resource transport is
	/// tracked separately from ordinary copyable aggregate values; structs
	/// without destructors may still own nested resource fields.
	/// </summary>
	internal TypeIdentity? Destructor { get; init; }

	/// <summary>
	/// Retains the source requirement that native object fields follow declaration order.
	/// </summary>
	internal bool IsSequentialLayout { get; init; }

	/// <summary>
	/// Heap formation may stage complete detached fields before publication.
	/// A scalar-field custom destructor retains its existing leaf contract;
	/// nested resources or reference-bearing fields need a different
	/// partial-formation and backing-lifetime proof.
	/// </summary>
	internal bool SupportsHeapFormation(IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		return !Fields.IsDefault && (Destructor is null
			? HirCopyableCallValue.SupportsHeapStorage(Type, shapes)
			: Fields.All(field => ScalarPrimitiveFacts.IsScalar(field.Type)));
	}
}
internal sealed record HirArrayShape(TypeIdentity Type, TypeIdentity Element, int Extent) : HirStorageShape(Type);

/// <summary>
/// A slice carries a dynamic extent; its backing storage and lifetime
/// are distinct from the slice descriptor itself.
/// </summary>
internal sealed record HirSliceShape(TypeIdentity Type, TypeIdentity Element) : HirStorageShape(Type);

/// <summary>
/// Raw-pointer transport never implies a safe loan or a bounds guarantee.
/// </summary>
internal sealed record HirRawPointerShape(TypeIdentity Type, TypeIdentity Element) : HirStorageShape(Type);
/// <summary>
/// A canonical tagged Option with a finite value payload. Ordinals identify
/// logical variants, never their physical discriminator encoding.
/// </summary>
internal sealed record HirOptionShape(TypeIdentity Type, TypeIdentity Payload, int SomeOrdinal, int NoneOrdinal) : HirStorageShape(Type)
{
	/// <summary>
	/// The payload is an existing safe reference, not a tagged storage
	/// slot. None is represented by absence of that reference.
	/// </summary>
	internal bool IsNpo { get; init; }
}

/// <summary>
/// Finite ordinary tagged-union storage. Variants are ordered by their
/// logical declaration slots, including void alternatives.
/// </summary>
internal sealed record HirUnionShape(TypeIdentity Type, ImmutableArray<HirStorageField> Variants) : HirStorageShape(Type);

/// <summary>
/// Untagged overlapping storage. Field ordinals identify declaration slots,
/// not active variants or distinct memory ranges.
/// </summary>
internal sealed record HirRawUnionShape(TypeIdentity Type, ImmutableArray<HirStorageField> Fields) : HirStorageShape(Type);

/// <summary>
/// Enum constants retain the selected declaration ordinal and the exact
/// numeric representation, without resolving a variant name again.
/// </summary>
internal sealed record HirEnumShape(TypeIdentity Type, TypeIdentity Storage, ImmutableArray<long> Values) : HirStorageShape(Type)
{
	/// <summary>
	/// Distinguishes the declaration that permits synthesized bitwise operations
	/// from ordinary enums with the same underlying integer representation.
	/// </summary>
	internal bool IsFlags { get; init; }

	/// <summary>
	/// Native object storage requires an explicitly declared underlying type.
	/// </summary>
	internal bool HasExplicitStorageType { get; init; }
}

/// <summary>
/// Nominal safe delegate signature, without hidden thunk parameters.
/// </summary>
internal sealed record HirDelegateShape(TypeIdentity Type, TypeIdentity ReturnType,
	ImmutableArray<TypeIdentity> Parameters, AbiSignatureIdentity? NativeAbi = null) : HirStorageShape(Type);

/// <summary>
/// Shared finite copyable value domain for safe callable transport
/// without an ownership or reference-state ABI.
/// </summary>
internal static class HirCopyableCallValue
{
	/// <summary>
	/// Owners, references and pointer-bearing aggregates require separate
	/// transport and lifetime contracts.
	/// </summary>
	internal static bool Supports(TypeIdentity type, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes, bool includeEnums = true)
	{
		return SupportsCore(type, shapes, includeEnums, includeTaggedStorage: false, includeStrings: false);
	}

	/// <summary>
	/// Proves that a finite logical value contains neither reference
	/// origins nor independent resource obligations. This is a backing
	/// isolation predicate, not permission to pass a value through a
	/// delegate, native ABI or an otherwise unsupported operation.
	/// </summary>
	internal static bool SupportsDetachedStorage(TypeIdentity type, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		return SupportsCore(type, shapes, includeEnums: true, includeTaggedStorage: true, includeStrings: false);
	}

	/// <summary>
	/// Proves that a body-local value can be represented as ordinary storage.
	/// Unlike detached snapshots, ordinary locals and parameters may contain
	/// finite immutable string references because their origins remain checked
	/// by the surrounding verified body.
	/// </summary>
	internal static bool SupportsOrdinaryStorage(TypeIdentity type, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		return SupportsCore(type, shapes, includeEnums: true, includeTaggedStorage: true, includeStrings: true, includeReferences: true);
	}

	/// <summary>
	/// Heap object formation admits ordinary immutable scalars and reference
	/// fields while excluding detached string snapshots.
	/// </summary>
	internal static bool SupportsHeapStorage(TypeIdentity type, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		return SupportsCore(type, shapes, includeEnums: true, includeTaggedStorage: true, includeStrings: false, includeReferences: true);
	}

	/// <summary>
	/// Closure capture storage admits detached values and the read-only
	/// receiver reference captured by a lambda in a ref-receiver method.
	/// </summary>
	internal static bool SupportsCaptureStorage(TypeIdentity type, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		return SupportsDetachedStorage(type, shapes)
			|| shapes.GetValueOrDefault(type) is HirReferenceShape { IsMutable: false };
	}

	/// <summary>
	/// Describes finite readonly reference-bearing value storage. This
	/// predicate is only a representation contract: origin, liveness,
	/// escape and backing transfer still require the exact checked body.
	/// It must not be used as detached argument or capture authorization.
	/// </summary>
	internal static bool SupportsReadonlyDescriptor(TypeIdentity type, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		var active = new HashSet<TypeIdentity>();
		var fact = Visit(type);
		return fact.Valid && fact.CarriesReference;

		(bool Valid, bool CarriesReference) Visit(TypeIdentity candidate)
		{
			if (candidate.IsDependent)
				return (false, false);

			if (SupportsDetachedStorage(candidate, shapes))
				return (true, false);

			if (!active.Add(candidate))
				return (false, false);

			var result = shapes.GetValueOrDefault(candidate) switch
			{
				HirReferenceShape { IsMutable: false } reference when reference.Type.Equals(candidate)
					&& SupportsDetachedStorage(reference.Referent, shapes) => (true, true),
				HirStructShape { Destructor: null } structure when structure.Type.Equals(candidate) && !structure.Fields.IsDefault
					=> VisitChildren(structure.Fields.Select(field => field.Type)),
				HirArrayShape array when array.Type.Equals(candidate) && array.Extent > 0
					&& shapes.GetValueOrDefault(array.Element) is not HirReferenceShape => Visit(array.Element),
				HirOptionShape option when option.Type.Equals(candidate) => Visit(option.Payload),
				HirResultShape resultShape when resultShape.Type.Equals(candidate)
					=> VisitChildren([resultShape.Ok.Payload, resultShape.Err.Payload]),
				HirUnionShape union when union.Type.Equals(candidate) && !union.Variants.IsDefaultOrEmpty
					=> VisitChildren(union.Variants.Select(variant => variant.Type)),
				_ => (false, false)
			};

			active.Remove(candidate);
			return result;
		}

		(bool Valid, bool CarriesReference) VisitChildren(IEnumerable<TypeIdentity> children)
		{
			var carriesReference = false;
			foreach (var child in children)
			{
				if (child.Equals(TypeSymbol.Void.Identity))
					continue;

				var fact = Visit(child);
				if (!fact.Valid)
					return (false, false);

				carriesReference |= fact.CarriesReference;
			}

			return (true, carriesReference);
		}
	}

	private static bool SupportsCore(TypeIdentity type, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes, bool includeEnums, bool includeTaggedStorage, bool includeStrings, bool includeReferences = false)
	{
		var active = new HashSet<TypeIdentity>();
		var verified = new HashSet<TypeIdentity>();
		return Visit(type);

		bool Visit(TypeIdentity candidate)
		{
			if (candidate.IsDependent)
				return false;

			if (ScalarPrimitiveFacts.IsScalar(candidate)
				|| includeStrings && candidate.Equals(TypeSymbol.String.Identity)
				|| shapes.GetValueOrDefault(candidate) is HirDelegateShape { NativeAbi: not null } || verified.Contains(candidate))
				return true;

			if (!active.Add(candidate))
			{
				if (!includeReferences)
					return false;

				var repeated = shapes.GetValueOrDefault(candidate);
				return repeated is HirOptionShape { IsNpo: true }
					|| repeated is HirReferenceShape activeReference
						&& shapes.GetValueOrDefault(activeReference.Referent) is not HirReferenceShape
						&& active.Contains(activeReference.Referent);
			}

			var valid = shapes.GetValueOrDefault(candidate) switch
			{
				HirEnumShape enumeration => includeEnums && enumeration.Type.Equals(candidate),
				HirReferenceShape reference when includeReferences => reference.Type.Equals(candidate)
					&& shapes.GetValueOrDefault(reference.Referent) is not HirReferenceShape
					&& (shapes.GetValueOrDefault(reference.Referent) is HirStructShape && active.Contains(reference.Referent)
						|| Visit(reference.Referent)),
				HirStructShape { Destructor: null } structure => structure.Type.Equals(candidate)
					&& !structure.Fields.IsDefault && structure.Fields.All(field => Visit(field.Type)),
				HirArrayShape array when includeTaggedStorage => array.Type.Equals(candidate)
					&& array.Extent > 0 && Visit(array.Element),
				HirOptionShape option when includeTaggedStorage && (includeReferences || !option.IsNpo) => option.Type.Equals(candidate)
					&& Visit(option.Payload),
				HirResultShape result when includeTaggedStorage => result.Type.Equals(candidate)
					&& (result.Ok.Payload.Equals(TypeSymbol.Void.Identity) || Visit(result.Ok.Payload))
					&& Visit(result.Err.Payload),
				HirDelegateShape { NativeAbi: null } delegateShape when includeTaggedStorage
					=> delegateShape.Type.Equals(candidate),
				HirRawPointerShape pointer when includeTaggedStorage
					=> pointer.Type.Equals(candidate),
				HirUnionShape union when includeTaggedStorage => union.Type.Equals(candidate)
					&& !union.Variants.IsDefaultOrEmpty && union.Variants.All(variant =>
						variant.Type.Equals(TypeSymbol.Void.Identity) || Visit(variant.Type)),
				_ => false
			};

			active.Remove(candidate);
			if (valid)
				verified.Add(candidate);

			return valid;
		}
	}
}

/// <summary>
/// Opaque compiler-owned formatting sink. It has no source-visible fields
/// and cannot be transported as an ordinary aggregate value.
/// </summary>
internal sealed record HirFormatterShape(TypeIdentity Type) : HirStorageShape(Type);

internal sealed record HirReferenceShape(TypeIdentity Type, TypeIdentity Referent, bool IsMutable) : HirStorageShape(Type);
internal readonly record struct HirStorageField(string Name, TypeIdentity Type);

/// <summary>
/// Current-revision adapter input for the checked finite binding plan.
/// Field ordinals identify selected member slots or initializer destinations.
/// The syntax index is not part of the immutable published HIR body.
/// </summary>
internal sealed record HirAggregateFact(TypeIdentity Type, ImmutableArray<int> FieldOrdinals);
internal sealed record HirAggregateBindings(ImmutableDictionary<TypeIdentity, HirStorageShape> Shapes,
	ImmutableDictionary<ExpressionSyntax, HirAggregateFact> Expressions);
