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

/// <summary>
/// Logical field layout of a struct in declaration order.
/// </summary>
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
		if (Fields.IsDefault)
		{
			return false;
		}

		if (Destructor is not null)
		{
			return Fields.All(field => ScalarPrimitiveFacts.IsScalar(field.Type));
		}

		return HirCopyableCallValue.SupportsHeapStorage(Type, shapes);
	}
}

/// <summary>
/// Fixed-length array storage with a statically known element count.
/// </summary>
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
		return SupportsCore(type, shapes, includeEnums: true, includeTaggedStorage: true, includeStrings: true, includeReferences: true, includeSlices: true);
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

		// <summary>
		// Validates one candidate shape and reports whether it carries a readonly reference.
		// </summary>
		(bool Valid, bool CarriesReference) Visit(TypeIdentity candidate)
		{
			if (candidate.IsDependent)
			{
				return (false, false);
			}

			if (SupportsDetachedStorage(candidate, shapes))
			{
				return (true, false);
			}

			var added = active.Add(candidate);
			if (!added)
			{
				return (false, false);
			}

			var result = (Valid: false, CarriesReference: false);

			switch (shapes.GetValueOrDefault(candidate))
			{
				case HirReferenceShape { IsMutable: false } reference:
					if (reference.Type.Equals(candidate) && SupportsDetachedStorage(reference.Referent, shapes))
					{
						result = (true, true);
					}

					break;

				case HirStructShape { Destructor: null } structure:
					if (structure.Type.Equals(candidate) && !structure.Fields.IsDefault)
					{
						result = VisitChildren(structure.Fields.Select(field => field.Type));
					}

					break;

				case HirArrayShape array:
					if (IsValidArray(array))
					{
						result = Visit(array.Element);
					}

					break;

				case HirOptionShape option:
					if (option.Type.Equals(candidate))
					{
						result = Visit(option.Payload);
					}

					break;

				case HirResultShape resultShape:
					if (resultShape.Type.Equals(candidate))
					{
						result = VisitChildren([resultShape.Ok.Payload, resultShape.Err.Payload]);
					}

					break;

				case HirUnionShape union:
					if (union.Type.Equals(candidate) && !union.Variants.IsDefaultOrEmpty)
					{
						result = VisitChildren(union.Variants.Select(variant => variant.Type));
					}

					break;
			}

			active.Remove(candidate);

			return result;

			// <summary>
			// Checks that an array shape matches its candidate and has a supported fixed extent.
			// </summary>
			bool IsValidArray(HirArrayShape array)
			{
				if (!array.Type.Equals(candidate))
				{
					return false;
				}

				if (array.Extent <= 0)
				{
					return false;
				}

				return shapes.GetValueOrDefault(array.Element) is not HirReferenceShape;
			}
		}

		// <summary>
		// Validates all children of an aggregate and combines their reference facts.
		// </summary>
		(bool Valid, bool CarriesReference) VisitChildren(IEnumerable<TypeIdentity> children)
		{
			var carriesReference = false;

			foreach (var child in children)
			{
				if (child.Equals(TypeSymbol.Void.Identity))
				{
					continue;
				}

				var fact = Visit(child);
				if (!fact.Valid)
				{
					return (false, false);
				}

				carriesReference |= fact.CarriesReference;
			}

			return (true, carriesReference);
		}
	}

	/// <summary>
	/// Checks the shared copyable storage domain using the caller-selected
	/// inclusion flags for enums, tagged storage, strings, and references.
	/// </summary>
	private static bool SupportsCore(TypeIdentity type, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes, bool includeEnums, bool includeTaggedStorage, bool includeStrings, bool includeReferences = false, bool includeSlices = false)
	{
		var active = new HashSet<TypeIdentity>();
		var verified = new HashSet<TypeIdentity>();

		return Visit(type);

		// <summary>
		// Validates one candidate while rejecting cycles unless a reference cycle is admitted.
		// </summary>
		bool Visit(TypeIdentity candidate)
		{
			if (candidate.IsDependent)
			{
				return false;
			}

			if (ScalarPrimitiveFacts.IsScalar(candidate))
			{
				return true;
			}

			if (includeStrings && candidate.Equals(TypeSymbol.String.Identity))
			{
				return true;
			}

			if (shapes.GetValueOrDefault(candidate) is HirDelegateShape { NativeAbi: not null })
			{
				return true;
			}

			if (verified.Contains(candidate))
			{
				return true;
			}

			var added = active.Add(candidate);
			if (!added)
			{
				if (!includeReferences)
				{
					return false;
				}

				var repeated = shapes.GetValueOrDefault(candidate);
				if (repeated is HirOptionShape { IsNpo: true })
				{
					return true;
				}

				if (repeated is not HirReferenceShape activeReference)
				{
					return false;
				}

				if (shapes.GetValueOrDefault(activeReference.Referent) is HirReferenceShape)
				{
					return false;
				}

				return active.Contains(activeReference.Referent);
			}

			var valid = false;

			switch (shapes.GetValueOrDefault(candidate))
			{
				case HirEnumShape enumeration:
					valid = includeEnums && enumeration.Type.Equals(candidate);

					break;

				case HirReferenceShape reference:
					if (includeReferences)
					{
						valid = IsValidReference(reference);
					}

					break;

				case HirStructShape { Destructor: null } structure:
					valid = IsValidStruct(structure);

					break;

				case HirArrayShape array:
					if (includeTaggedStorage)
					{
						valid = IsValidArray(array);
					}

					break;

				case HirSliceShape slice:
					if (includeSlices)
					{
						valid = IsValidSlice(slice);
					}

					break;

				case HirOptionShape option:
					if (includeTaggedStorage)
					{
						if (includeReferences || !option.IsNpo)
						{
							valid = IsValidOption(option);
						}
					}

					break;

				case HirResultShape result:
					if (includeTaggedStorage)
					{
						valid = IsValidResult(result);
					}

					break;

				case HirDelegateShape { NativeAbi: null } delegateShape:
					if (includeTaggedStorage)
					{
						valid = delegateShape.Type.Equals(candidate);
					}

					break;

				case HirRawPointerShape pointer:
					if (includeTaggedStorage)
					{
						valid = pointer.Type.Equals(candidate);
					}

					break;

				case HirUnionShape union:
					if (includeTaggedStorage)
					{
						valid = IsValidUnion(union);
					}

					break;
			}

			active.Remove(candidate);

			if (valid)
			{
				verified.Add(candidate);
			}

			return valid;

			// <summary>
			// Checks that a reference shape targets the candidate with a non-reference referent.
			// </summary>
			bool IsValidReference(HirReferenceShape reference)
			{
				if (!reference.Type.Equals(candidate))
				{
					return false;
				}

				if (shapes.GetValueOrDefault(reference.Referent) is HirReferenceShape)
				{
					return false;
				}

				if (shapes.GetValueOrDefault(reference.Referent) is HirStructShape && active.Contains(reference.Referent))
				{
					return true;
				}

				return Visit(reference.Referent);
			}

			// <summary>
			// Checks that a struct shape targets the candidate and all fields are supported.
			// </summary>
			bool IsValidStruct(HirStructShape structure)
			{
				if (!structure.Type.Equals(candidate))
				{
					return false;
				}

				if (structure.Fields.IsDefault)
				{
					return false;
				}

				return structure.Fields.All(field => Visit(field.Type));
			}

			// <summary>
			// Checks that an array shape targets the candidate with a positive extent and supported element.
			// </summary>
			bool IsValidArray(HirArrayShape array)
			{
				if (!array.Type.Equals(candidate))
				{
					return false;
				}

				if (array.Extent <= 0)
				{
					return false;
				}

				return Visit(array.Element);
			}

			// <summary>
			// Checks that a slice shape matches its candidate and admits scalar,
			// string, enum, or finite option element storage.
			// </summary>
			bool IsValidSlice(HirSliceShape slice)
			{
				if (!slice.Type.Equals(candidate))
				{
					return false;
				}

				if (ScalarPrimitiveFacts.IsScalar(slice.Element) || slice.Element.Equals(TypeSymbol.String.Identity))
				{
					return true;
				}

				if (shapes.GetValueOrDefault(slice.Element) is not (HirEnumShape or HirOptionShape))
				{
					return false;
				}

				return Visit(slice.Element);
			}

			// <summary>
			// Checks that an option shape targets the candidate and its payload is supported.
			// </summary>
			bool IsValidOption(HirOptionShape option)
			{
				if (!option.Type.Equals(candidate))
				{
					return false;
				}

				return Visit(option.Payload);
			}

			// <summary>
			// Checks that a Result shape targets the candidate and both variant payloads are supported.
			// </summary>
			bool IsValidResult(HirResultShape result)
			{
				if (!result.Type.Equals(candidate))
				{
					return false;
				}

				if (!result.Ok.Payload.Equals(TypeSymbol.Void.Identity))
				{
					if (!Visit(result.Ok.Payload))
					{
						return false;
					}
				}

				return Visit(result.Err.Payload);
			}

			// <summary>
			// Checks that a union shape targets the candidate and all variants are supported.
			// </summary>
			bool IsValidUnion(HirUnionShape union)
			{
				if (!union.Type.Equals(candidate))
				{
					return false;
				}

				if (union.Variants.IsDefaultOrEmpty)
				{
					return false;
				}

				return union.Variants.All(variant => variant.Type.Equals(TypeSymbol.Void.Identity) || Visit(variant.Type));
			}
		}
	}
}

/// <summary>
/// Opaque compiler-owned formatting sink. It has no source-visible fields
/// and cannot be transported as an ordinary aggregate value.
/// </summary>
internal sealed record HirFormatterShape(TypeIdentity Type) : HirStorageShape(Type);

/// <summary>
/// Safe reference storage whose referent type and mutability restrict access.
/// </summary>
internal sealed record HirReferenceShape(TypeIdentity Type, TypeIdentity Referent, bool IsMutable) : HirStorageShape(Type);

/// <summary>
/// One named logical field inside aggregate storage.
/// </summary>
internal readonly record struct HirStorageField(string Name, TypeIdentity Type);

/// <summary>
/// Current-revision adapter input for the checked finite binding plan.
/// Field ordinals identify selected member slots or initializer destinations.
/// The syntax index is not part of the immutable published HIR body.
/// </summary>
internal sealed record HirAggregateFact(TypeIdentity Type, ImmutableArray<int> FieldOrdinals);

/// <summary>
/// Storage shapes and per-expression aggregate facts for one checked binding revision.
/// </summary>
internal sealed record HirAggregateBindings(ImmutableDictionary<TypeIdentity, HirStorageShape> Shapes,
	ImmutableDictionary<ExpressionSyntax, HirAggregateFact> Expressions);
