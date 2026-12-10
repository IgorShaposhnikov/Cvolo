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
	internal static bool IsSupported(TypeIdentity type, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		if (ScalarPrimitiveFacts.IsScalar(type))
			return true;

		return shapes.GetValueOrDefault(type) switch
		{
			HirEnumShape => true,
			HirOptionShape => true,
			HirArrayShape array => IsSupported(array.Element, shapes),
			HirStructShape { Destructor: null } structure => structure.Fields.All(field => IsSupported(field.Type, shapes)),
			_ => false
		};
	}
}
