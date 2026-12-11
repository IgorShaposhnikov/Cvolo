using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// The current normalized value subset uses scalar and nominal enum
/// transport plus non-owning Result payloads. All aggregate facts are
/// taken from the frozen HIR storage contracts.
/// </summary>
internal static class MirTypeContracts
{
	internal static bool SupportsValue(TypeIdentity type, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		if (SupportsPayload(type, shapes))
			return true;

		return shapes.GetValueOrDefault(type) is HirResultShape result && result.Type.Equals(type)
			&& (type.IsNominalDeclaration || type.ConstructedArity > 0)
			&& result.Ok.Ordinal is 0 or 1 && result.Err.Ordinal == 1 - result.Ok.Ordinal
			&& (result.Ok.Payload.Equals(TypeSymbol.Void.Identity) || SupportsPayload(result.Ok.Payload, shapes))
			&& SupportsPayload(result.Err.Payload, shapes);
	}

	private static bool SupportsPayload(TypeIdentity type, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		return !type.IsDependent && (ScalarPrimitiveFacts.IsScalar(type)
			|| shapes.GetValueOrDefault(type) is HirEnumShape enumeration && enumeration.Type.Equals(type)
				&& type.IsNominalDeclaration && HirVerifier.IsValidEnumStorage(enumeration));
	}

	internal static bool SupportsSignature(HirSignature signature, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		return !signature.Parameters.IsDefault
			&& (SupportsValue(signature.ReturnType, shapes) || signature.ReturnType.Equals(TypeSymbol.Void.Identity))
			&& signature.Parameters.All(parameter => parameter.PassingMode == HirPassingMode.Value && SupportsValue(parameter.Type, shapes));
	}

	internal static bool SupportsCall(HirCallSelection selection, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		return !selection.Arguments.IsDefault && SupportsSignature(selection.Signature, shapes) && selection.IsValid()
			&& selection.Kind is (CallableKind.Free or CallableKind.Associated) && selection.ReceiverParameterCount == 0 && !selection.IsDelegate
			&& !selection.IsNative && !selection.IsVariadic && selection.Intrinsic is null;
	}
}
