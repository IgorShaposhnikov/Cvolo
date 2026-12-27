using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// The current normalized value subset uses finite logical storage.
/// All aggregate facts are
/// taken from the frozen HIR storage contracts.
/// </summary>
internal static class MirTypeContracts
{
	/// <summary>
	/// Admits finite logical value storage, without assigning physical layout
	/// or treating a resource-bearing aggregate as a copyable scalar.
	/// </summary>
	internal static bool SupportsValue(TypeIdentity type, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		var active = new HashSet<TypeIdentity>();
		var verified = new HashSet<TypeIdentity>();
		return Visit(type);

		bool DelegateValue(TypeIdentity value, HirDelegateShape callable)
		{
			return callable.NativeAbi is not null ? ScalarPrimitiveFacts.IsScalar(value)
				: HirCopyableCallValue.Supports(value, shapes) && Visit(value);
		}

		bool Visit(TypeIdentity candidate)
		{
			if (candidate.IsDependent)
				return false;

			if (ScalarPrimitiveFacts.IsScalar(candidate) || candidate.Equals(TypeSymbol.String.Identity) || verified.Contains(candidate))
				return true;

			if (shapes.GetValueOrDefault(candidate) is HirRawPointerShape && active.Contains(candidate))
				return true;

			if (!active.Add(candidate) || !shapes.TryGetValue(candidate, out var shape) || !shape.Type.Equals(candidate))
				return false;

			var nominal = candidate.IsNominalDeclaration || candidate.ConstructedArity > 0;
			var valid = shape switch
			{
				HirFormatterShape => candidate.IsNominalDeclaration,
				HirDelegateShape callable => nominal && !callable.Parameters.IsDefault
					&& (callable.ReturnType.Equals(TypeSymbol.Void.Identity) || DelegateValue(callable.ReturnType, callable))
					&& callable.Parameters.All(parameter => DelegateValue(parameter, callable))
					&& (callable.NativeAbi is null || callable.NativeAbi.MatchesNativeSourceSignature(callable.ReturnType, callable.Parameters)),
				HirEnumShape enumeration => candidate.IsNominalDeclaration && HirVerifier.IsValidEnumStorage(enumeration),
				HirStructShape structure => nominal && !structure.Fields.IsDefault
					&& structure.Fields.Select(field => field.Name).Distinct(StringComparer.Ordinal).Count() == structure.Fields.Length
					&& (structure.Destructor is null || !structure.Destructor.IsDependent
						&& ReferenceEquals(structure.Destructor.Universe, candidate.Universe))
					&& structure.Fields.All(field => Visit(field.Type)),
				HirArrayShape array => array.Extent > 0 && candidate.MatchesArray(array.Element, array.Extent)
					&& shapes.GetValueOrDefault(array.Element) is not HirReferenceShape && Visit(array.Element),
				HirRawPointerShape pointer => candidate.MatchesRawPointer(pointer.Element)
					&& (pointer.Element.Equals(TypeSymbol.Void.Identity) || ScalarPrimitiveFacts.IsScalar(pointer.Element)
						|| shapes.GetValueOrDefault(pointer.Element) is (HirArrayShape or HirStructShape)
							&& (active.Contains(pointer.Element) || Visit(pointer.Element))),
				HirRawUnionShape union => candidate.IsNominalDeclaration && !union.Fields.IsDefaultOrEmpty
					&& union.Fields.Select(field => field.Name).Distinct(StringComparer.Ordinal).Count() == union.Fields.Length
					&& union.Fields.All(field => Visit(field.Type) && IsNativeObject(field.Type, shapes)),
				HirSliceShape slice => candidate.MatchesSlice(slice.Element)
					&& (ScalarPrimitiveFacts.IsScalar(slice.Element) || slice.Element.Equals(TypeSymbol.String.Identity)
						|| shapes.GetValueOrDefault(slice.Element) is HirEnumShape && Visit(slice.Element)),
				HirReferenceShape reference => candidate.MatchesReference(reference.Referent, reference.IsMutable)
					&& shapes.GetValueOrDefault(reference.Referent) is not HirReferenceShape
					&& (ScalarPrimitiveFacts.IsScalar(reference.Referent) || reference.Referent.Equals(TypeSymbol.String.Identity)
						|| shapes.ContainsKey(reference.Referent)),
				HirOptionShape option => candidate.MatchesSingleTypeArgument(option.Payload)
					&& option.SomeOrdinal is 0 or 1 && option.NoneOrdinal == 1 - option.SomeOrdinal
					&& option.IsNpo == (shapes.GetValueOrDefault(option.Payload) is HirReferenceShape) && Visit(option.Payload),
				HirResultShape result => nominal && result.Ok.Ordinal is 0 or 1 && result.Err.Ordinal == 1 - result.Ok.Ordinal
					&& shapes.GetValueOrDefault(result.Ok.Payload) is not HirReferenceShape
					&& shapes.GetValueOrDefault(result.Err.Payload) is not HirReferenceShape
					&& (result.Ok.Payload.Equals(TypeSymbol.Void.Identity) || Visit(result.Ok.Payload)) && Visit(result.Err.Payload),
				HirUnionShape union => nominal && !union.Variants.IsDefaultOrEmpty
					&& union.Variants.Select(field => field.Name).Distinct(StringComparer.Ordinal).Count() == union.Variants.Length
					&& union.Variants.All(field => field.Type.Equals(TypeSymbol.Void.Identity)
						|| shapes.GetValueOrDefault(field.Type) is not HirReferenceShape && Visit(field.Type)),
				_ => false
			};

			active.Remove(candidate);
			if (valid)
				verified.Add(candidate);

			return valid;
		}
	}

	/// <summary>
	/// Logical ownership for already admitted finite storage. This does
	/// not imply that any particular instance or projection is live.
	/// </summary>
	internal static bool IsOwned(TypeIdentity type, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		if (type.Equals(TypeSymbol.String.Identity))
			return true;

		return shapes.GetValueOrDefault(type) switch
		{
			HirStructShape structure => structure.Destructor is not null || structure.Fields.Any(field => IsOwned(field.Type, shapes)),
			HirArrayShape array => IsOwned(array.Element, shapes),
			HirOptionShape option => !option.IsNpo && IsOwned(option.Payload, shapes),
			HirResultShape result => IsOwned(result.Ok.Payload, shapes) || IsOwned(result.Err.Payload, shapes),
			HirUnionShape union => union.Variants.Any(field => IsOwned(field.Type, shapes)),
			_ => false
		};
	}

	/// <summary>
	/// A pattern observes either a detached copyable value or an existing
	/// reference. Owning values cannot be copied merely to inspect a tag.
	/// </summary>
	internal static TypeIdentity? PatternOwner(TypeIdentity subject, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		if (!SupportsValue(subject, shapes))
			return null;

		if (shapes.GetValueOrDefault(subject) is HirReferenceShape reference)
			return reference.Referent;

		return IsOwned(subject, shapes) ? null : subject;
	}

	internal static TypeIdentity? VariantPayload(TypeIdentity type, int variant, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		return shapes.GetValueOrDefault(type) switch
		{
			HirOptionShape option when variant == option.SomeOrdinal => option.Payload,
			HirOptionShape option when variant == option.NoneOrdinal => TypeSymbol.Void.Identity,
			HirResultShape result when variant == result.Ok.Ordinal => result.Ok.Payload,
			HirResultShape result when variant == result.Err.Ordinal => result.Err.Payload,
			HirUnionShape union when variant >= 0 && variant < union.Variants.Length => union.Variants[variant].Type,
			_ => null
		};
	}

	internal static bool SupportsSignature(HirSignature signature, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		return !signature.Parameters.IsDefault
			&& (SupportsValue(signature.ReturnType, shapes) || signature.ReturnType.Equals(TypeSymbol.Void.Identity))
			&& MatchesArrayState(signature.ReturnType, signature.ReturnArrayState, shapes)
			&& signature.Parameters.All(parameter => SupportsValue(parameter.Type, shapes)
				&& MatchesArrayState(parameter.Type, parameter.ArrayState, shapes)
				&& (shapes.GetValueOrDefault(parameter.Type) is HirReferenceShape reference
					? parameter.Default is null && parameter.PassingMode == (reference.IsMutable ? HirPassingMode.MutableReference : HirPassingMode.ReadOnlyReference)
					: shapes.GetValueOrDefault(parameter.Type) is HirRawPointerShape
						? parameter.Default is null && parameter.PassingMode == HirPassingMode.RawPointer
						: parameter.PassingMode == HirPassingMode.Value));
	}

	private static bool MatchesArrayState(TypeIdentity type, OwnershipArrayStatePlan? state, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		return shapes.GetValueOrDefault(type) is HirArrayShape array && IsOwned(type, shapes)
			? OwnershipArrayStatePlan.Matches(state, array) : state is null;
	}

	/// <summary>
	/// Admitted native object storage is distinct from managed value storage.
	/// In particular, an ordinary aggregate does not gain a C ABI by being finite.
	/// </summary>
	internal static bool IsNativeObject(TypeIdentity type, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		if (ScalarPrimitiveFacts.IsScalar(type))
			return true;

		return shapes.GetValueOrDefault(type) switch
		{
			HirRawPointerShape or HirDelegateShape { NativeAbi: not null } or HirEnumShape { HasExplicitStorageType: true } => true,
			HirArrayShape array => IsNativeObject(array.Element, shapes),
			HirRawUnionShape union => union.Fields.All(field => IsNativeObject(field.Type, shapes)),
			HirStructShape { IsSequentialLayout: true, Destructor: null } structure => structure.Fields.All(field => IsNativeObject(field.Type, shapes)),
			_ => false
		};
	}

	internal static bool MatchesDelegateSignature(HirDelegateShape shape, HirSignature signature)
	{
		return shape.ReturnType.Equals(signature.ReturnType) && !signature.Parameters.IsDefault
			&& signature.Parameters.All(parameter => parameter.PassingMode == HirPassingMode.Value && parameter.Default is null)
			&& shape.Parameters.SequenceEqual(signature.Parameters.Select(parameter => parameter.Type));
	}

	internal static bool SupportsDelegateCall(HirCallSelection selection, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		return !selection.Arguments.IsDefault && selection.IsValid() && selection.IsDelegate && !selection.IsVariadic
			&& selection.Kind == CallableKind.Free && selection.Receiver is null && selection.Intrinsic is null
			&& selection.WrittenArgumentCount == selection.Arguments.Length
			&& shapes.GetValueOrDefault(selection.Signature.Callable) is HirDelegateShape shape
			&& SupportsValue(shape.Type, shapes) && (shape.NativeAbi is not null) == selection.IsNative
			&& MatchesDelegateSignature(shape, selection.Signature);
	}

	internal static bool SupportsNativeCall(HirCallSelection selection, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		return !selection.Arguments.IsDefault && SupportsSignature(selection.Signature, shapes) && selection.IsValid()
			&& selection.IsNative && !selection.IsDelegate && selection.Receiver is null && selection.Intrinsic is null
			&& selection.Kind is CallableKind.Free or CallableKind.Associated
			&& (selection.Signature.ReturnType.Equals(TypeSymbol.Void.Identity) || IsNativeObject(selection.Signature.ReturnType, shapes))
			&& selection.Signature.Parameters.All(parameter => parameter.Type.Equals(TypeSymbol.String.Identity) || IsNativeObject(parameter.Type, shapes));
	}

	internal static bool SupportsCall(HirCallSelection selection, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		return !selection.Arguments.IsDefault && SupportsSignature(selection.Signature, shapes) && selection.IsValid()
			&& !selection.IsDelegate && !selection.IsNative && !selection.IsVariadic && selection.Intrinsic is null
			&& (selection.Receiver is { } receiver
				? receiver.PassingMode is HirPassingMode.ReadOnlyReference or HirPassingMode.MutableReference
					&& (receiver.Source.Kind is HirReceiverKind.ConstructorDestination or HirReceiverKind.DelegatingDestination
						? selection.Kind == CallableKind.Free && receiver.PassingMode == HirPassingMode.MutableReference
						: selection.Kind == CallableKind.InstanceExtension
							&& receiver.Source.Kind is HirReceiverKind.ExplicitValue or HirReceiverKind.ImplicitThis)
				: selection.Kind is CallableKind.Free or CallableKind.Associated);
	}
}
