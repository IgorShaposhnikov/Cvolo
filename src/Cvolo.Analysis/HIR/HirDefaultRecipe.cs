using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.HIR;

/// <summary>
/// The finite logical formation domain shared by the builder and verifier.
/// Eligibility is established by semantic validation before HIR publication;
/// this check only ensures the selected recipe is representable in HIR.
/// </summary>
internal static class HirDefaultRecipe
{
	/// <summary>
	/// A represented default can form an owning container only if every
	/// active resource obligation is absent. A canonical Option selects
	/// None without recursively forming its potentially owning payload.
	/// The producer must independently establish semantic defaultability.
	/// </summary>
	internal static bool FormsWithoutActiveResources(TypeIdentity type, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		var active = new HashSet<TypeIdentity>();
		var completed = new HashSet<TypeIdentity>();

		return Visit(type);

		// <summary>
		// Proves that one candidate storage shape forms without reaching an active
		// owning resource boundary.
		// </summary>
		bool Visit(TypeIdentity candidate)
		{
			if (ScalarPrimitiveFacts.IsScalar(candidate))
			{
				return true;
			}

			if (candidate.Equals(TypeSymbol.String.Identity))
			{
				return true;
			}

			if (completed.Contains(candidate))
			{
				return true;
			}

			var added = active.Add(candidate);
			if (!added)
			{
				return false;
			}

			var valid = shapes.GetValueOrDefault(candidate) switch
			{
				HirEnumShape => true,
				HirRawPointerShape => true,
				HirReferenceShape => true,
				HirDelegateShape { NativeAbi: not null } => true,
				HirOptionShape option => option.SomeOrdinal is 0 or 1 && option.NoneOrdinal == 1 - option.SomeOrdinal,
				HirArrayShape array => array.Extent > 0 && Visit(array.Element),
				HirStructShape { Destructor: null } structure => !structure.Fields.IsDefault && structure.Fields.All(field => Visit(field.Type)),
				HirUnionShape union => union.Variants.All(variant => Visit(variant.Type)),
				_ => false
			};

			active.Remove(candidate);

			if (valid)
			{
				completed.Add(candidate);
			}

			return valid;
		}
	}

	/// <summary>
	/// Checks whether the storage shape can be formed from a represented default recipe.
	/// </summary>
	internal static bool IsSupported(TypeIdentity type, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		if (ScalarPrimitiveFacts.IsScalar(type) || type.Equals(TypeSymbol.String.Identity))
			return true;

		return shapes.GetValueOrDefault(type) switch
		{
			HirEnumShape => true,
			HirDelegateShape { NativeAbi: not null } => true,
			HirRawPointerShape => true,
			HirReferenceShape => true,
			HirOptionShape => true,
			HirArrayShape array => IsSupported(array.Element, shapes),
			HirStructShape { Destructor: null } structure => structure.Fields.All(field => IsSupported(field.Type, shapes)),
			HirUnionShape union => union.Variants.All(variant => IsSupported(variant.Type, shapes)),
			_ => false
		};
	}
}
